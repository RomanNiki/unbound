using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine.Experimental.Audio;

namespace UnityEngine.Experimental.Video
{
    public unsafe static partial class VideoPlayerExtensions
    {
        public static AudioSampleProvider GetAudioSampleProvider(this global::UnityEngine.Video.VideoPlayer vp, ushort trackIndex)
        {
            if (vp == null) throw new NullReferenceException();
            if (trackIndex >= vp.controlledAudioTrackCount)
                throw new ArgumentOutOfRangeException(nameof(trackIndex), $"VideoPlayer is currently configured with {vp.controlledAudioTrackCount} tracks.");
            if (vp.audioOutputMode != global::UnityEngine.Video.VideoAudioOutputMode.APIOnly)
                throw new InvalidOperationException("VideoPlayer.GetAudioSampleProvider requires audioOutputMode to be APIOnly.");
            if (!Compat.VideoAudioApiOnlyMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Experimental.Video.VideoPlayerExtensions.GetAudioSampleProvider");
                return null;
            }
            uint id = vp.InternalGetAudioSampleProviderId(trackIndex);
            var provider = AudioSampleProvider.Lookup(id, vp, trackIndex);
            if (provider == null)
                throw new InvalidOperationException($"VideoPlayer.GetAudioSampleProvider could not get provider for track {trackIndex}.");
            if (provider.owner != vp)
                throw new InvalidOperationException("Internal error: VideoPlayer.GetAudioSampleProvider got provider used by another object.");
            if (provider.trackIndex != trackIndex)
                throw new InvalidOperationException($"Internal error: VideoPlayer.GetAudioSampleProvider got provider for track {provider.trackIndex} instead of {trackIndex}.");
            return provider;
        }

        internal static uint InternalGetAudioSampleProviderId(this global::UnityEngine.Video.VideoPlayer vp, ushort trackIndex)
        {
            if (vp == null || !Compat.VideoAudioApiOnlyMeasured) return 0u;
            return vp.GetAudioSampleProviderIdInternal(trackIndex);
        }
    }
}

namespace UnityEngine.Video
{
    /// <summary>
    /// A VideoPlayer's sound: each enabled audio track it controls is decoded by the host (ffmpeg)
    /// into a streamed clip played by a voice of the track's AudioSource (AudioSource output: the
    /// source's settings, volume and filters apply; its clip is left alone), of a hidden 2D source
    /// (Direct output: the track's direct volume and mute), or into an
    /// <see cref="AudioSampleProvider"/> ring buffer (APIOnly output: measured in
    /// tests/projects/videoaudioapi, Unity 6000.0.71f1). The sound plays while the pictures play,
    /// is silent while they are paused, starts again at their time when they start, are sought or
    /// loop, and keeps its pitch at another playback speed, skipping what faster pictures leave
    /// behind (measured: tests/projects/videoaudio, Unity 6000.0.71f1). A target source reports
    /// itself playing from the time a track plays through it, also after the player stops (as the
    /// Editor's does). Sound below normal speed is not implemented (said once; silent).
    /// </summary>
    public sealed partial class VideoPlayer
    {
        sealed class AudioTrack
        {
            internal ushort Index;
            internal AudioClip Clip;
            internal ulong Stream;
            internal ulong Voice;
            internal AudioSource Source;
            internal bool VoicePlaying;
            internal bool Playing;
            internal float Speed = 1f;
            internal bool ApiOnly;
            internal uint ProviderId;
            internal int Channels;
            internal uint SampleRate;
            internal float[] PullBuffer;
        }

        readonly List<AudioTrack> m_AudioPlayback = new List<AudioTrack>();
        readonly List<uint> m_DeferredRemoveProviders = new List<uint>();
        /// <summary>The time a seek or loop starts the sound again at on its next update.</summary>
        double? m_AudioRestart;
        /// <summary>A start: the sound syncs to the pictures (decoding again only when it drifted).</summary>
        bool m_AudioSync;
        /// <summary>When the last drift check was sent (real time); at most every 0.25 s.</summary>
        float m_AudioSyncedAt = float.NegativeInfinity;
        readonly List<AudioSource> m_ClaimedSources = new List<AudioSource>();
        GameObject m_DirectAudio;
        bool m_ApiOnlyWarned;

        void RestartAudio(double time) => m_AudioRestart = time;

        void SyncAudio() => m_AudioSync = true;

        /// <summary>The rate the pictures move at: the playback speed, scaled by Time.timeScale unless
        /// the player follows unscaled time.</summary>
        internal float EffectiveAudioSpeed => m_TimeUpdateMode == VideoTimeUpdateMode.UnscaledGameTime ? m_PlaybackSpeed : m_PlaybackSpeed * Time.timeScale;

        /// <summary>A track's sound plays through a source: it reports itself playing from then on.</summary>
        internal void ClaimAudioSource(AudioSource source)
        {
            if (source.m_VideoAudioClaimed) return;
            source.m_VideoAudioClaimed = true;
            if (!m_ClaimedSources.Contains(source)) m_ClaimedSources.Add(source);
        }

        /// <summary>What the decoder is told this update: a new decoder starts at the pictures'
        /// time and a seek or loop starts it again at its time (restart); a start, and the periodic
        /// check while playing, sync it to the pictures (video.rs AudioStream: decoding again only
        /// when the sound drifted).</summary>
        internal static (double? Restart, double? Sync) AudioControlTimes(bool opened, double? restart, bool sync, bool check, double time)
        {
            double? again = opened ? time : restart;
            return (again, again == null && (sync || check) ? time : (double?)null);
        }

        /// <summary>The sources this player's sound played through stop reporting themselves playing
        /// when it is destroyed (unmeasured: the Editor's answer then).</summary>
        internal void ReleaseAudioClaims()
        {
            foreach (var source in m_ClaimedSources)
                if (source != null) source.m_VideoAudioClaimed = false;
            m_ClaimedSources.Clear();
        }

        static void AudioCall(string request, object body)
        {
            try { VideoClip.Call(request, JsonSerializer.Serialize(body)); }
            catch (Exception e) { Debug.LogWarning($"Unbound: a video's sound could not be played: {e.Message}"); }
        }

        /// <summary>The source a track's voice plays through, or none.</summary>
        AudioSource AudioTarget(ushort index)
        {
            if (m_AudioOutputMode == VideoAudioOutputMode.AudioSource) return Track(index).Source;
            if (m_AudioOutputMode != VideoAudioOutputMode.Direct) return null;
            if (m_DirectAudio == null)
            {
                m_DirectAudio = new GameObject("VideoPlayer direct audio") { hideFlags = HideFlags.HideAndDontSave };
                var source = m_DirectAudio.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.spatialBlend = 0f;
            }
            return m_DirectAudio.GetComponent<AudioSource>();
        }

        const int ApiPullChunkFrames = 4096;

        internal uint GetAudioSampleProviderIdInternal(ushort trackIndex)
        {
            if (!m_Prepared || m_AudioOutputMode != VideoAudioOutputMode.APIOnly) return 0u;
            for (int i = 0; i < m_AudioPlayback.Count; i++)
            {
                var track = m_AudioPlayback[i];
                if (track.Index == trackIndex && track.ApiOnly) return track.ProviderId;
            }
            return 0u;
        }

        /// <summary>Keeps every controlled track's sound in step with the pictures this update.</summary>
        void UpdateAudio()
        {
            FlushDeferredProviders();
            bool apiOnly = m_AudioOutputMode == VideoAudioOutputMode.APIOnly && Compat.VideoAudioApiOnlyMeasured;
            if (m_AudioOutputMode == VideoAudioOutputMode.APIOnly && !Compat.VideoAudioApiOnlyMeasured
                && m_SourceAudioTracks > 0 && m_Playing && !m_ApiOnlyWarned)
            {
                m_ApiOnlyWarned = true;
                Stubs.Ignored("UnityEngine.Video.VideoPlayer API Only audio output", "no AudioSampleProvider receives the video's sound");
            }
            bool output = m_Prepared && m_File != null
                && (m_AudioOutputMode == VideoAudioOutputMode.AudioSource || m_AudioOutputMode == VideoAudioOutputMode.Direct || apiOnly);
            int count = output ? Math.Min((int)controlledAudioTrackCount, m_SourceAudioTracks) : 0;
            bool playing = m_Playing && !m_Paused && !m_StartPending;
            float speed = EffectiveAudioSpeed;
            // Completely halted playback (speed <= 0 or Time.timeScale == 0) mutes video audio;
            // slow-motion (0 < speed < 1) resamples decoded frames in the native AudioStream.
            if (playing && speed <= 0f)
                playing = false;
            double? restart = m_AudioRestart;
            m_AudioRestart = null;
            bool sync = m_AudioSync;
            m_AudioSync = false;
            float now = Time.realtimeSinceStartup;
            bool check = playing && now - m_AudioSyncedAt >= 0.25f;
            if (check) m_AudioSyncedAt = now;
            for (ushort i = 0; i < count; i++)
            {
                var settings = Track(i);
                var source = apiOnly ? null : AudioTarget(i);
                AudioTrack track = null;
                foreach (var t in m_AudioPlayback)
                    if (t.Index == i) { track = t; break; }
                if (track != null && track.ApiOnly != apiOnly)
                {
                    CloseAudio(track);
                    track = null;
                }
                if (!settings.Enabled || (!apiOnly && source == null))
                {
                    if (track != null) CloseAudio(track);
                    continue;
                }
                // A prepared player opens its tracks before it plays, so their sound is decoded
                // when it starts (the Editor's sound starts with the pictures: videoaudio *.timing).
                bool opened = false;
                if (track == null)
                {
                    track = apiOnly ? OpenApiOnlyAudio(i) : OpenAudio(i);
                    if (track == null) continue;
                    opened = true;
                }
                var (again, syncTo) = AudioControlTimes(opened, restart, sync, check, m_Time);
                if (apiOnly)
                {
                    if (playing && speed != 1f)
                        Stubs.Ignored("UnityEngine.Video.VideoPlayer APIOnly audio at playback speed other than 1", "speed resampling is unmeasured and falls back to skipping decoded chunks");
                    if (again.HasValue || playing != track.Playing || speed != track.Speed)
                    {
                        AudioCall("video-audio-control", new
                        {
                            id = track.Stream,
                            playing,
                            speed = (double)speed,
                            restart = again,
                            sync = (double?)null,
                        });
                        if (speed != track.Speed)
                            AudioSampleProvider.SetSpeedInternal(track.ProviderId, speed);
                        track.Playing = playing;
                        track.Speed = speed;
                    }
                    if (restart.HasValue)
                        AudioSampleProvider.ClearBufferedFramesInternal(track.ProviderId);
                    AudioSampleProvider.SetOutputEnabledInternal(track.ProviderId, playing);
                    if (!m_Paused && (playing || !m_Playing))
                        PumpApiOnlyAudio(track);
                    continue;
                }
                if (track.Source != source)
                {
                    StopVoice(track);
                    track.Source = source;
                }
                // The source's OnAudioFilterRead scripts filter the track's voice as its own.
                bool hasFilter = AudioFilters.Update(track.Voice, source.gameObject);
                if (source.m_HasFilter != hasFilter) source.m_HasFilter = hasFilter;
                float volume = m_AudioOutputMode == VideoAudioOutputMode.Direct ? (settings.Mute ? 0f : settings.Volume) : source.m_Volume;
                source.SendPacket(track.Voice, track.Clip, volume, false);
                // A target's pitch (its own, Doppler, its mixer group's) changes how fast the voice
                // reads the track (unmeasured in the Editor): the sound drifts and is brought back.
                if (source.m_Pitch != 1f)
                    Stubs.Ignored("UnityEngine.Video.VideoPlayer sound through a source of pitch other than 1", "the video's sound is read at the source's pitch and kept in step by waits and restarts");
                // The decoder is told first (a seek or loop starts it over, so the voice reads no
                // earlier sound), then a seek or loop starts the voice again too: what the mixer read
                // ahead is dropped and the streamed clip's frames count from 0 again.
                if (again.HasValue || syncTo.HasValue || playing != track.Playing || speed != track.Speed)
                {
                    AudioCall("video-audio-control", new
                    {
                        id = track.Stream,
                        playing,
                        speed = (double)speed,
                        restart = again,
                        sync = syncTo,
                    });
                    track.Playing = playing;
                    track.Speed = speed;
                }
                if (restart.HasValue) StopVoice(track);
                if (!track.VoicePlaying && playing && source.isActiveAndEnabled)
                {
                    AudioBackend.Current.Command(track.Voice, new AudioSourceCommand { Kind = AudioCommandKind.Play });
                    track.VoicePlaying = true;
                    if (m_AudioOutputMode == VideoAudioOutputMode.AudioSource) ClaimAudioSource(source);
                }
            }
            for (int k = m_AudioPlayback.Count - 1; k >= 0; k--)
                if (m_AudioPlayback[k].Index >= count) CloseAudio(m_AudioPlayback[k]);
        }

        static void PumpApiOnlyAudio(AudioTrack track)
        {
            int channels = track.Channels;
            if (channels <= 0 || track.PullBuffer == null) return;
            int remainingBudget = (int)track.SampleRate;
            while (remainingBudget > 0)
            {
                uint free = AudioSampleProvider.FreeSampleFrameCountInternal(track.ProviderId);
                if (free == 0) break;
                int wantFrames = Math.Min(ApiPullChunkFrames, Math.Min((int)free, remainingBudget));
                if (wantFrames <= 0) break;
                int gotFrames = Native.VideoAudioPull(track.Stream, track.PullBuffer.AsSpan(0, wantFrames * channels));
                if (gotFrames <= 0) break;
                AudioSampleProvider.QueueSampleFramesInternal(track.ProviderId, track.PullBuffer.AsSpan(0, gotFrames * channels), (uint)gotFrames);
                remainingBudget -= gotFrames;
                if (gotFrames < wantFrames) break;
            }
        }

        AudioTrack OpenApiOnlyAudio(ushort index)
        {
            var info = m_SourceAudioTrackInfo != null && index < m_SourceAudioTrackInfo.Length ? m_SourceAudioTrackInfo[index] : default;
            ushort channels = (ushort)Math.Max(1, (int)info.Channels);
            uint rate = info.SampleRate > 0 ? info.SampleRate : 48000u;
            uint providerId = AudioSampleProvider.CreateProviderInternal(channels, rate);
            AudioSampleProvider.SetOutputEnabledInternal(providerId, false);
            try
            {
                using var reply = JsonDocument.Parse(VideoClip.Call("video-audio-open", JsonSerializer.Serialize(new
                {
                    clip = 0UL, path = m_File, track = (int)index, channels = (int)channels, rate = (int)rate,
                })));
                var track = new AudioTrack
                {
                    Index = index,
                    Stream = reply.RootElement.GetProperty("id").GetUInt64(),
                    ApiOnly = true,
                    ProviderId = providerId,
                    Channels = channels,
                    SampleRate = rate,
                    PullBuffer = new float[ApiPullChunkFrames * channels],
                };
                m_AudioPlayback.Add(track);
                return track;
            }
            catch (Exception e)
            {
                AudioSampleProvider.InternalRemove(providerId);
                Debug.LogWarning($"Unbound: the sound of video '{m_Name}' could not be played: {e.Message}");
                return null;
            }
        }

        AudioTrack OpenAudio(ushort index)
        {
            var info = m_SourceAudioTrackInfo != null && index < m_SourceAudioTrackInfo.Length ? m_SourceAudioTrackInfo[index] : default;
            int channels = Math.Max(1, (int)info.Channels);
            int rate = info.SampleRate > 0 ? (int)info.SampleRate : 48000;
            // A streamed clip much longer than any video: its data comes from the decoder.
            int frames = (int)Math.Min(int.MaxValue / 2, (long)rate * 3600 * 6);
            var clip = AudioClip.Create("VideoPlayer audio " + index, frames, channels, rate, true, _ => { });
            clip.hideFlags = HideFlags.HideAndDontSave;
            try
            {
                using var reply = JsonDocument.Parse(VideoClip.Call("video-audio-open", JsonSerializer.Serialize(new
                {
                    clip = clip.m_Handle, path = m_File, track = (int)index, channels, rate,
                })));
                var track = new AudioTrack { Index = index, Clip = clip, Stream = reply.RootElement.GetProperty("id").GetUInt64(), Voice = AudioBackend.NextHandle() };
                m_AudioPlayback.Add(track);
                return track;
            }
            catch (Exception e)
            {
                Object.DestroyImmediate(clip);
                Debug.LogWarning($"Unbound: the sound of video '{m_Name}' could not be played: {e.Message}");
                return null;
            }
        }

        static void StopVoice(AudioTrack track)
        {
            if (!track.VoicePlaying) return;
            AudioBackend.Current.Command(track.Voice, new AudioSourceCommand { Kind = AudioCommandKind.Stop });
            track.VoicePlaying = false;
        }

        void FlushDeferredProviders()
        {
            if (m_DeferredRemoveProviders.Count == 0) return;
            for (int i = 0; i < m_DeferredRemoveProviders.Count; i++)
                AudioSampleProvider.InternalRemove(m_DeferredRemoveProviders[i]);
            m_DeferredRemoveProviders.Clear();
        }

        void CloseAudio(AudioTrack track)
        {
            if (track.ApiOnly)
            {
                AudioSampleProvider.SetOutputEnabledInternal(track.ProviderId, false);
                m_DeferredRemoveProviders.Add(track.ProviderId);
                AudioCall("video-audio-close", new { id = track.Stream });
                m_AudioPlayback.Remove(track);
                return;
            }
            StopVoice(track);
            AudioBackend.Current.ReleaseSource(track.Voice);
            AudioFilters.Forget(track.Voice);
            AudioCall("video-audio-close", new { id = track.Stream });
            if (track.Clip != null) Object.DestroyImmediate(track.Clip);
            m_AudioPlayback.Remove(track);
        }

        /// <summary>Stops every track's sound (the player stops, is released or destroyed).</summary>
        void CloseAllAudio()
        {
            for (int k = m_AudioPlayback.Count - 1; k >= 0; k--) CloseAudio(m_AudioPlayback[k]);
            m_AudioRestart = null;
            if (m_DirectAudio != null)
            {
                Object.DestroyImmediate(m_DirectAudio);
                m_DirectAudio = null;
            }
        }
    }
}
