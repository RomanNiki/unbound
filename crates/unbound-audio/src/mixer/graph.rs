use super::*;

#[derive(Default)]
pub(super) struct DeferredListenerReturn {
    pub(super) bypass: bool,
    pub(super) zone: bool,
}

pub(super) fn sum_listener_return(
    mix: &mut [f32],
    extra: &mut [f32],
    front: &[f32],
    lanes: &[f32],
    n: usize,
    pairs: usize,
) {
    for (sample, value) in mix[..n * 2].iter_mut().zip(&front[..n * 2]) {
        *sample += *value;
    }
    for pair in 0..pairs {
        let range = pair * BLOCK * 2..pair * BLOCK * 2 + n * 2;
        for (sample, value) in extra[range.clone()].iter_mut().zip(&lanes[range]) {
            *sample += *value;
        }
    }
}

impl Mixer {
    /// Renders `out.len() / channels` frames of interleaved output.
    pub fn render(&mut self, out: &mut [f32], channels: usize) {
        let channels = channels.max(1);
        let frames = out.len() / channels;
        let mono = self.config.speaker_mode == speaker_mode::MONO;
        if self.has_native_mixer_plugin {
            let mut done = 0;
            while done < frames {
                if self.dsp_queue_pos >= self.dsp_queue_len {
                    self.render_whole_dsp_block();
                }
                let take = (frames - done).min(self.dsp_queue_len - self.dsp_queue_pos);
                let pos = self.dsp_queue_pos;
                let stride = self.dsp_queue_len * 2;
                let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                    samples: &self.dsp_mix_extra[pos * 2..],
                    stride,
                    channels: self.config.output_channels() - 2,
                });
                spread(
                    &self.dsp_mix[pos * 2..(pos + take) * 2],
                    extra,
                    &mut out[done * channels..(done + take) * channels],
                    mono,
                );
                if self.dsp_deferred.bypass || self.dsp_deferred.zone {
                    let mut sub_done = 0;
                    while sub_done < take {
                        let sub = (take - sub_done).min(BLOCK);
                        let p = pos + sub_done;
                        self.mix[..sub * 2].fill(0.0);
                        self.mix_extra.fill(0.0);
                        let pairs = self.config.extra_pairs();
                        if self.dsp_deferred.bypass {
                            for (m, b) in self.mix[..sub * 2]
                                .iter_mut()
                                .zip(&self.dsp_listener_bypass[p * 2..(p + sub) * 2])
                            {
                                *m += *b;
                            }
                            for pair in 0..pairs {
                                let dst = &mut self.mix_extra
                                    [pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2];
                                let src = &self.dsp_listener_bypass_extra
                                    [pair * stride + p * 2..pair * stride + (p + sub) * 2];
                                for (m, b) in dst.iter_mut().zip(src) {
                                    *m += *b;
                                }
                            }
                        }
                        if self.dsp_deferred.zone {
                            for (m, b) in self.mix[..sub * 2]
                                .iter_mut()
                                .zip(&self.dsp_zone_input[p * 2..(p + sub) * 2])
                            {
                                *m += *b;
                            }
                            for pair in 0..pairs {
                                let dst = &mut self.mix_extra
                                    [pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2];
                                let src = &self.dsp_zone_extra
                                    [pair * stride + p * 2..pair * stride + (p + sub) * 2];
                                for (m, b) in dst.iter_mut().zip(src) {
                                    *m += *b;
                                }
                            }
                        }
                        let extra = (pairs > 0).then(|| Extra {
                            samples: &self.mix_extra,
                            stride: BLOCK * 2,
                            channels: self.config.output_channels() - 2,
                        });
                        spread(
                            &self.mix[..sub * 2],
                            extra,
                            &mut self.capture_listener_return
                                [(done + sub_done) * channels..(done + sub_done + sub) * channels],
                            mono,
                        );
                        self.capture_listener_return_used = true;
                        sub_done += sub;
                    }
                }
                self.dsp_queue_pos += take;
                self.frames += take as u64;
                done += take;
            }
            return;
        }
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < frames {
            let n = (frames - done).min(BLOCK);
            let deferred = self.render_block(n);
            let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                samples: &self.mix_extra,
                stride: BLOCK * 2,
                channels: self.config.output_channels() - 2,
            });
            spread(
                &self.mix[..n * 2],
                extra,
                &mut out[done * channels..(done + n) * channels],
                mono,
            );
            if deferred.bypass || deferred.zone {
                self.mix[..n * 2].fill(0.0);
                self.mix_extra.fill(0.0);
                if deferred.bypass {
                    sum_listener_return(
                        &mut self.mix,
                        &mut self.mix_extra,
                        &self.listener_bypass,
                        &self.listener_bypass_extra,
                        n,
                        self.config.extra_pairs(),
                    );
                }
                if deferred.zone {
                    sum_listener_return(
                        &mut self.mix,
                        &mut self.mix_extra,
                        &self.zone_input,
                        &self.zone_extra,
                        n,
                        self.config.extra_pairs(),
                    );
                }
                let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                    samples: &self.mix_extra,
                    stride: BLOCK * 2,
                    channels: self.config.output_channels() - 2,
                });
                spread(
                    &self.mix[..n * 2],
                    extra,
                    &mut self.capture_listener_return[done * channels..(done + n) * channels],
                    mono,
                );
                self.capture_listener_return_used = true;
            }
            done += n;
        }
    }

    /// The virtual device's work for `frames` frames of real time (no output device). A device
    /// mixes on its own thread while the game's frame runs, so a long frame (a stall) costs the
    /// game nothing; here the frame's real time is mixed as the next frame starts. Beyond the
    /// last [`Mixer::catch_up_window`] frames it is caught up: every source moves, ends and
    /// starts as when mixed, sources whose samples scripts read (filters, output data) are
    /// rendered and call their filters for every dsp buffer, but nothing is mixed and the graph
    /// (groups, zone, listener components) holds still; the window is then mixed whole, so the
    /// output data read after it holds mixed audio. A listener script filter or an observed group
    /// needs every buffer of the mix: then everything is mixed.
    pub fn advance_virtual(&mut self, frames: usize) {
        let window = self.catch_up_window();
        let observed = self.listener_filter && self.callback.is_some()
            || self.group_nodes.values().any(|node| node.spec.observe);
        if frames > window && !observed {
            self.catching_up = true;
            self.advance(frames - window);
            self.catching_up = false;
            self.advance(window);
        } else {
            self.advance(frames);
        }
    }

    /// The frames a virtual advance mixes whole: half a second and at least the output-data
    /// ring, in whole dsp buffers.
    pub(super) fn catch_up_window(&self) -> usize {
        let buffer = (self.config.buffer_size as usize).max(1);
        RING_FRAMES
            .max(self.config.sample_rate as usize / 2)
            .div_ceil(buffer)
            * buffer
    }

    /// True when any suspendable mixer root (`enable_suspend && suspend_threshold > 0`) either
    /// carries mid-window RMS energy or has an unmuted routed source that can emit samples
    /// (including through nested `outputAudioMixerGroup` ancestors).
    pub(super) fn suspendable_roots_need_mix(&self) -> bool {
        if self.root_mixers.is_empty() {
            return false;
        }
        let mut any_suspendable = false;
        for &handle in &self.root_mixers {
            let Some(node) = self.group_nodes.get(&handle) else {
                continue;
            };
            if !node.spec.enable_suspend || node.spec.suspend_threshold <= 0.0 {
                continue;
            }
            if !node.suspended && node.energy > 0.0 {
                return true;
            }
            any_suspendable = true;
        }
        if !any_suspendable {
            return false;
        }
        let t0 = self.frames;
        for source in self.sources.values() {
            if source.params.group == 0 {
                continue;
            }
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_audio = source.main.is_some()
                || !source.one_shots.is_empty()
                || (!filter && source.filtered_offset < source.filtered.len())
                || source.chain_tail.is_some_and(|end| t0 < end)
                || (filter && source.filter_started);
            if !has_audio {
                continue;
            }
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(node) = self.group_nodes.get(&handle) else {
                    break;
                };
                if node.spec.muted {
                    break;
                }
                if handle == node.spec.mixer
                    && node.spec.enable_suspend
                    && node.spec.suspend_threshold > 0.0
                    && (!node.suspended || source.active())
                {
                    return true;
                }
                handle = node.spec.parent;
            }
        }
        false
    }

    /// True when mixed audio samples must be computed for the device, listener scripts/filters,
    /// listener output reads, reverb zones, stateful/observed mixer groups, or active suspendable
    /// mixer roots that evaluate RMS thresholds.
    pub(super) fn needs_mix(&self) -> bool {
        !self.catching_up
            && (!self.discard_output
                || (self.listener_filter && self.callback.is_some())
                || !self.listener_chain.filters.is_empty()
                || self.listener_output_wanted.load(Ordering::Acquire)
                || self.zone.is_some()
                || self.groups_need_mix
                || self.suspendable_roots_need_mix())
    }

    /// Advances the clock by `frames` without an output device.
    pub fn advance(&mut self, frames: usize) {
        if frames == 0 {
            return;
        }
        if self.has_native_mixer_plugin {
            let mut done = 0;
            while done < frames {
                if self.dsp_queue_pos >= self.dsp_queue_len {
                    self.render_whole_dsp_block();
                }
                let take = (frames - done).min(self.dsp_queue_len - self.dsp_queue_pos);
                self.dsp_queue_pos += take;
                self.frames += take as u64;
                done += take;
            }
            return;
        }
        if !self.needs_mix() && self.try_advance_fast(frames) {
            return;
        }
        if self.try_advance_suspendable_final_window(frames) {
            return;
        }
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < frames {
            let n = (frames - done).min(BLOCK);
            self.render_block(n);
            done += n;
        }
    }

    /// When output is discarded and only Attenuation-only suspendable roots require RMS tracking
    /// across multiple aligned DSP windows, analytically skips `[t0, last_w)` when all active
    /// voices and Attenuation gains are steady over `[t0, t1)`, then runs exact `render_block` on
    /// the final DSP window `[last_w, t1)`. If every active non-suspended suspendable root reaches
    /// its RMS threshold in `[last_w, t1)`, `last_active == last_w` and `energy == 0.0` are
    /// bit-exact; otherwise restores the pre-prefix snapshot and returns `false` for full rendering.
    pub(super) fn try_advance_suspendable_final_window(&mut self, frames: usize) -> bool {
        if !self.discard_output
            || self.catching_up
            || self.listener_paused
            || self.groups_need_mix
            || self.zone.is_some()
            || self.listener_output_wanted.load(Ordering::Acquire)
            || (self.listener_filter && self.callback.is_some())
            || !self.listener_chain.filters.is_empty()
            || self.group_nodes.is_empty()
        {
            return false;
        }
        let dsp_frames = self.config.buffer_size.max(1) as u64;
        let t0 = self.frames;
        let t1 = t0 + frames as u64;
        if t0 % dsp_frames != 0
            || frames < 2 * dsp_frames as usize
            || frames % dsp_frames as usize != 0
        {
            return false;
        }

        // Match `render_block`'s initial activation/wake at `t0`.
        self.activate_and_wake_mixers();
        self.refresh_active_mixer_roots();

        let fade_done_at = self.input_fade_curve.len().max(dsp_frames as usize);
        for (&handle, node) in &self.group_nodes {
            let root = node.spec.mixer;
            let root_node = self.group_nodes.get(&root);
            if root_node.is_some_and(|r| r.suspended)
                || (root != 0 && !self.activated_mixers.contains(&root))
            {
                continue;
            }
            if root == handle
                && node.spec.enable_suspend
                && node.spec.suspend_threshold > 0.0
                && node.energy > 0.0
            {
                return false;
            }
            if node.input_fade {
                let fade_start = if node.spec.input_fade_from_mixer {
                    root_node.map_or(node.rendered, |r| r.rendered)
                } else {
                    node.rendered
                };
                if fade_start < fade_done_at {
                    return false;
                }
            }
            if !node.is_attenuation_steady() {
                return false;
            }
        }

        let out_rate = self.config.sample_rate.max(1);
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let has_listener = self.has_listener;
        let config = self.config;
        let speakers = self.speakers;
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let prefix = frames - dsp_frames as usize;
        let last_w = t1 - dsp_frames;

        self.saved_voices.clear();
        self.saved_frontiers.clear();

        // Pass 1: validate every active source/voice without mutating mixer state and record the
        // precomputed voice plans + rollback snapshots in pre-allocated scratch vectors.
        for (&handle, source) in &self.sources {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            if !is_simple_unheard_source(source, filter, has_queued, tail) {
                return false;
            }
            let s = source_spatial(&source.params, &listener, config, speakers.as_ref());
            let (pitch, gains) = source_playback_params(
                source,
                &s,
                &self.groups,
                &self.group_nodes,
                listener_volume,
                has_listener,
                config,
                speakers,
                multichannel_voices,
            );
            let looping = flags & source_flags::LOOP != 0;
            let measured_resampling = source.params.has(source_flags::DECODED_RESAMPLING);
            let measured_matrix = source.params.has(source_flags::SPATIAL_STEREO);
            let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
            let mut plan_voice =
                |voice: &Voice, one_shot: Option<usize>, voice_looping: bool| -> bool {
                    let Some(clip) = store.clips.get(&voice.clip) else {
                        return false;
                    };
                    if clip.frames == 0 || !voice.position.is_finite() {
                        return false;
                    }
                    let Some((target, entries, _)) = voice_target(&gains, Some(clip)) else {
                        return false;
                    };
                    if voice.paused {
                        return true;
                    }
                    if !voice.submitted
                        || voice.start_pending
                        || voice.start_at > t0
                        || voice.end_at < t1
                    {
                        return false;
                    }
                    // On unmeasured linear ramps (`!SPATIAL_STEREO`), `render_voice` ramps across
                    // `min(frames, BLOCK)`. If `prefix < BLOCK`, snapping `voice.matrix = target`
                    // before `[last_w, t1)` would skip the ramp inside the final window.
                    if !measured_matrix && prefix < BLOCK && !voice.fresh && voice.matrix != target
                    {
                        return false;
                    }
                    let step = pitch.for_clip(clip, stream_completion).step(
                        clip.rate,
                        out_rate,
                        measured_matrix && voice.stream.is_none(),
                        measured_resampling && voice.stream.is_none(),
                    );
                    if !step.is_finite() {
                        return false;
                    }
                    if !voice_looping {
                        let clip_frames = clip.frames as f64;
                        if voice.position < 0.0 || voice.position >= clip_frames {
                            return false;
                        }
                        let end_pos = voice.position + step * frames as f64;
                        if step > 0.0 && end_pos >= clip_frames - 1.0 {
                            return false;
                        }
                        if step < 0.0 && end_pos <= 1.0 {
                            return false;
                        }
                    }
                    self.saved_voices.push(SavedVoiceState {
                        source: handle,
                        one_shot,
                        position: voice.position,
                        matrix: voice.matrix,
                        fresh: voice.fresh,
                        fade_frames: voice.fade_frames,
                        fade_delta: voice.fade_delta,
                        fade_matrix: voice.fade_matrix,
                        rendered: voice.rendered,
                        pitch,
                        target,
                        entries,
                        looping: voice_looping,
                        measured_resampling,
                        measured_matrix,
                    });
                    true
                };
            if let Some(main) = &source.main
                && !plan_voice(main, None, looping)
            {
                return false;
            }
            for (idx, shot) in source.one_shots.iter().enumerate() {
                if !plan_voice(shot, Some(idx), false) {
                    return false;
                }
            }
            self.saved_frontiers
                .push((handle, source.completion_frontier));
        }

        // Pass 2: advance `[t0, last_w)` using the validated voice plans and snapshot group state.
        #[cfg(test)]
        let saved_mixed_frames = self.mixed_frames;

        self.saved_groups.clear();
        self.saved_effects.clear();

        let Self {
            sources,
            clip_store,
            group_nodes,
            group_order,
            activated_mixers,
            saved_voices,
            saved_frontiers,
            saved_groups,
            saved_effects,
            ..
        } = self;

        {
            let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
            for saved in saved_voices.iter() {
                if let Some(source) = sources.get_mut(&saved.source) {
                    let voice = match saved.one_shot {
                        None => source.main.as_mut(),
                        Some(idx) => source.one_shots.get_mut(idx),
                    };
                    if let Some(voice) = voice {
                        let clip = store.clips.get(&voice.clip);
                        let finished = advance_unheard_voice(
                            voice,
                            clip,
                            prefix,
                            t0,
                            saved.pitch,
                            out_rate,
                            saved.target,
                            saved.entries,
                            saved.looping,
                            saved.measured_resampling,
                            saved.measured_matrix,
                            stream_completion,
                        );
                        debug_assert!(finished.is_none());
                    }
                }
            }
        }
        for &(handle, _) in saved_frontiers.iter() {
            if let Some(source) = sources.get_mut(&handle) {
                source.completion_frontier = last_w;
            }
        }

        let prev_window_start = last_w - dsp_frames;
        for &handle in group_order.iter() {
            let root = group_nodes[&handle].spec.mixer;
            if group_nodes.get(&root).is_some_and(|node| node.suspended)
                || (root != 0 && !activated_mixers.contains(&root))
            {
                continue;
            }
            let node = group_nodes.get_mut(&handle).unwrap();
            saved_groups.push(SavedGroupState {
                handle,
                rendered: node.rendered,
                last_active: node.last_active,
                energy: node.energy,
            });
            for (idx, effect) in node.effects.iter().enumerate() {
                let (frames, ramp_position) = effect.steady_state();
                saved_effects.push(SavedEffectState {
                    group: handle,
                    lane: None,
                    index: idx,
                    frames,
                    ramp_position,
                });
            }
            for (lane_idx, lane) in node.lanes.iter().enumerate() {
                for (idx, effect) in lane.effects.iter().enumerate() {
                    let (frames, ramp_position) = effect.steady_state();
                    saved_effects.push(SavedEffectState {
                        group: handle,
                        lane: Some(lane_idx),
                        index: idx,
                        frames,
                        ramp_position,
                    });
                }
            }
            node.rendered += prefix;
            node.advance_attenuation_only(prefix);
            if root == handle {
                if node.spec.suspend_threshold <= 0.0 {
                    node.last_active = prev_window_start;
                }
                node.energy = 0.0;
            }
        }
        self.frames = last_w;

        // Render the final single DSP window `[last_w, t1)` with exact `render_block`.
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < dsp_frames as usize {
            let n = (dsp_frames as usize - done).min(BLOCK);
            self.render_block(n);
            done += n;
        }

        // Confirm that every active non-suspended suspendable root reached its RMS threshold in
        // `[last_w, t1)`. If so, no earlier window in `[t0, last_w)` can change `last_active`.
        let all_confirmed = self.active_roots.iter().all(|root_handle| {
            self.group_nodes.get(root_handle).is_none_or(|node| {
                node.suspended
                    || !node.spec.enable_suspend
                    || node.spec.suspend_threshold <= 0.0
                    || node.last_active == last_w
            })
        });
        if all_confirmed {
            return true;
        }

        // Roll back to `t0` so the caller runs exact `render_block` across `[t0, t1)`.
        self.frames = t0;
        #[cfg(test)]
        {
            self.mixed_frames = saved_mixed_frames;
        }
        for saved in &self.saved_voices {
            if let Some(source) = self.sources.get_mut(&saved.source) {
                let voice = match saved.one_shot {
                    None => source.main.as_mut(),
                    Some(idx) => source.one_shots.get_mut(idx),
                };
                if let Some(voice) = voice {
                    voice.position = saved.position;
                    voice.matrix = saved.matrix;
                    voice.fresh = saved.fresh;
                    voice.fade_frames = saved.fade_frames;
                    voice.fade_delta = saved.fade_delta;
                    voice.fade_matrix = saved.fade_matrix;
                    voice.rendered = saved.rendered;
                }
            }
        }
        for &(handle, frontier) in &self.saved_frontiers {
            if let Some(source) = self.sources.get_mut(&handle) {
                source.completion_frontier = frontier;
            }
        }
        for saved in &self.saved_groups {
            if let Some(node) = self.group_nodes.get_mut(&saved.handle) {
                node.rendered = saved.rendered;
                node.last_active = saved.last_active;
                node.energy = saved.energy;
            }
        }
        for saved in &self.saved_effects {
            if let Some(node) = self.group_nodes.get_mut(&saved.group) {
                let effect = match saved.lane {
                    None => node.effects.get_mut(saved.index),
                    Some(lane_idx) => node
                        .lanes
                        .get_mut(lane_idx)
                        .and_then(|l| l.effects.get_mut(saved.index)),
                };
                if let Some(effect) = effect {
                    effect.restore_steady_state(saved.frames, saved.ramp_position);
                }
            }
        }
        false
    }

    /// Advances all unheard decoded voices and Attenuation-only mixer groups across `frames` in
    /// one O(sources + groups) pass when no PCM output, filter, stream, plugin, stateful graph
    /// effect, or active suspendable mixer RMS window needs block-by-block rendering. Returns
    /// `false` without mutating state if any source requires full block rendering.
    pub(super) fn try_advance_fast(&mut self, frames: usize) -> bool {
        let t0 = self.frames;
        let dsp_frames = self.config.buffer_size.max(1) as u64;
        for source in self.sources.values() {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            if !is_simple_unheard_source(source, filter, has_queued, tail) {
                return false;
            }
        }

        if !self.group_nodes.is_empty() {
            self.activate_and_wake_mixers();
        }
        let out_rate = self.config.sample_rate.max(1);
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let listener_paused = self.listener_paused;
        let has_listener = self.has_listener;
        let config = self.config;
        let speakers = self.speakers;
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let t1 = t0 + frames as u64;

        let Self {
            sources,
            clip_store,
            groups,
            group_nodes,
            voice_priority,
            ..
        } = self;
        let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
        let clips = &store.clips;

        voice_priority.clear();
        for (&handle, source) in sources.iter_mut() {
            if source.is_virtual {
                source.is_virtual = false;
                source.state_may_have_changed = true;
            }
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                source.chain_tail = None;
                if !filter {
                    source.filtered.clear();
                    source.filtered_offset = 0;
                }
                if !source.components_stopped {
                    source.reset_chains();
                }
                continue;
            }
            let s = source_spatial(&source.params, &listener, config, speakers.as_ref());
            source.spatializer_pre_attn = 1.0;
            source.spatializer_post_attn = 1.0;
            source.spatial = s;
            if has_voices && !(listener_paused && flags & source_flags::IGNORE_LISTENER_PAUSE == 0)
            {
                let (pitch, gains) = source_playback_params(
                    source,
                    &s,
                    groups,
                    group_nodes,
                    listener_volume,
                    has_listener,
                    config,
                    speakers,
                    multichannel_voices,
                );
                let looping = flags & source_flags::LOOP != 0;
                source.completion_frontier = t1.div_ceil(dsp_frames) * dsp_frames;
                advance_unheard_source_voices(
                    source,
                    clips,
                    frames,
                    t0,
                    dsp_frames,
                    pitch,
                    out_rate,
                    &gains,
                    looping,
                    stream_completion,
                );
            }
            if source.active() {
                voice_priority.push((
                    handle,
                    source.params.priority,
                    s.audibility * source.params.volume,
                ));
            }
        }
        if voice_priority.len() > config.real_voices {
            voice_priority.select_nth_unstable_by(config.real_voices, |a, b| {
                a.1.cmp(&b.1).then(b.2.total_cmp(&a.2)).then(a.0.cmp(&b.0))
            });
            for (index, &(handle, _, _)) in voice_priority.iter().enumerate() {
                let is_virtual = index >= config.real_voices;
                let source = sources.get_mut(&handle).unwrap();
                if source.is_virtual != is_virtual {
                    source.is_virtual = is_virtual;
                    source.state_may_have_changed = true;
                }
            }
        }

        if !self.catching_up && !self.group_nodes.is_empty() {
            let window = dsp_frames;
            let crossed_window = t1 / window > t0 / window;
            let last_window_start = if crossed_window {
                (t1 / window - 1) * window
            } else {
                0
            };
            for &handle in &self.group_order {
                let root = self.group_nodes[&handle].spec.mixer;
                if self
                    .group_nodes
                    .get(&root)
                    .is_some_and(|node| node.suspended)
                    || (root != 0 && !self.activated_mixers.contains(&root))
                {
                    continue;
                }
                let node = self.group_nodes.get_mut(&handle).unwrap();
                node.rendered += frames;
                node.advance_attenuation_only(frames);
                if root == handle && crossed_window {
                    if node.spec.suspend_threshold <= 0.0 {
                        node.last_active = last_window_start;
                    }
                    node.energy = 0.0;
                }
            }
        }

        self.frames = t1;
        true
    }

    /// Renders one complete `config.buffer_size`-frame DSP block through all sources, the full
    /// AudioMixer group graph (running native mixer DSP plugins synchronously with zero block
    /// latency), and the listener/zone pipeline, leaving the output ready to drain in `dsp_mix`.
    pub(super) fn render_whole_dsp_block(&mut self) {
        let dsp = (self.config.buffer_size as usize).max(1);
        let stride = dsp * 2;
        let pairs = self.config.extra_pairs();
        let block_t0 = self.frames;
        let has_listener = self.has_listener;
        let callback = self.callback;
        self.activate_and_wake_mixers();
        let need_mix = self.needs_mix();
        let listener_components = !self.listener_chain.filters.is_empty();
        let script_active = self.listener_filter && has_listener && callback.is_some();
        let measured_script_route = self.surround_effects && script_active;
        let measured_listener_pipeline =
            self.listener_chain_measured && script_active && listener_components;
        let listener_effects = listener_components || measured_script_route;
        let zone_on = self.zone.is_some() && need_mix;

        self.dsp_mix[..dsp * 2].fill(0.0);
        if listener_effects {
            self.dsp_listener_bypass[..dsp * 2].fill(0.0);
        }
        if zone_on {
            self.dsp_zone_input[..dsp * 2].fill(0.0);
        }
        for node in self.group_nodes.values_mut() {
            node.buffer[..dsp * 2].fill(0.0);
            for lane in &mut node.lanes {
                lane.buffer[..dsp * 2].fill(0.0);
            }
        }
        for sidechain in self.sidechains.values_mut() {
            sidechain[..dsp * 2].fill(0.0);
        }
        for (pair, sidechains) in self.sidechain_lanes.iter_mut().enumerate().take(pairs) {
            sidechains.values_mut().for_each(|s| s[..dsp * 2].fill(0.0));
            let range = pair * stride..pair * stride + dsp * 2;
            self.dsp_mix_extra[range.clone()].fill(0.0);
            if listener_effects {
                self.dsp_listener_bypass_extra[range.clone()].fill(0.0);
            }
            if zone_on {
                self.dsp_zone_extra[range].fill(0.0);
            }
        }

        self.bump_spatial_epoch();
        let mut listener_bypass_used = false;
        let mut off = 0;
        while off < dsp {
            let sub = (dsp - off).min(BLOCK);
            listener_bypass_used |= self.render_sources_range(
                sub,
                block_t0 + off as u64,
                off,
                stride,
                true,
                need_mix,
                listener_effects,
                zone_on,
            );
            off += sub;
        }

        let mut deferred = DeferredListenerReturn::default();
        if !self.catching_up {
            #[cfg(test)]
            if need_mix {
                self.mixed_frames += dsp as u64;
            }
            self.render_groups_range(dsp, block_t0, true, stride);
            let mut off = 0;
            while off < dsp {
                let sub = (dsp - off).min(BLOCK);
                let src_base = off * 2;
                let src_end = src_base + sub * 2;
                self.mix[..sub * 2].copy_from_slice(&self.dsp_mix[src_base..src_end]);
                if listener_effects {
                    self.listener_bypass[..sub * 2]
                        .copy_from_slice(&self.dsp_listener_bypass[src_base..src_end]);
                }
                if zone_on {
                    self.zone_input[..sub * 2]
                        .copy_from_slice(&self.dsp_zone_input[src_base..src_end]);
                }
                for pair in 0..pairs {
                    let b_range = pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2;
                    let d_range = pair * stride + src_base..pair * stride + src_end;
                    self.mix_extra[b_range.clone()]
                        .copy_from_slice(&self.dsp_mix_extra[d_range.clone()]);
                    if listener_effects {
                        self.listener_bypass_extra[b_range.clone()]
                            .copy_from_slice(&self.dsp_listener_bypass_extra[d_range.clone()]);
                    }
                    if zone_on {
                        self.zone_extra[b_range].copy_from_slice(&self.dsp_zone_extra[d_range]);
                    }
                }
                let sub_def = self.render_listener_block(
                    sub,
                    pairs,
                    has_listener,
                    listener_components,
                    script_active,
                    measured_script_route,
                    measured_listener_pipeline,
                    zone_on,
                    listener_bypass_used,
                );
                deferred.bypass |= sub_def.bypass;
                deferred.zone |= sub_def.zone;
                self.dsp_mix[src_base..src_end].copy_from_slice(&self.mix[..sub * 2]);
                if sub_def.zone {
                    self.dsp_zone_input[src_base..src_end]
                        .copy_from_slice(&self.zone_input[..sub * 2]);
                }
                for pair in 0..pairs {
                    let b_range = pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2;
                    let d_range = pair * stride + src_base..pair * stride + src_end;
                    self.dsp_mix_extra[d_range.clone()]
                        .copy_from_slice(&self.mix_extra[b_range.clone()]);
                    if sub_def.zone {
                        self.dsp_zone_extra[d_range].copy_from_slice(&self.zone_extra[b_range]);
                    }
                }
                off += sub;
            }
        }
        self.dsp_queue_pos = 0;
        self.dsp_queue_len = dsp;
        self.dsp_deferred = deferred;
    }

    pub(super) fn bump_spatial_epoch(&mut self) {
        self.spatial_epoch = self.spatial_epoch.wrapping_add(1);
        if self.spatial_epoch == 0 {
            self.spatial_epoch = 1;
            for source in self.sources.values_mut() {
                source.cached_spatial_epoch = 0;
            }
        }
    }

    pub(super) fn render_block(&mut self, n: usize) -> DeferredListenerReturn {
        let t0 = self.frames;
        let callback = self.callback;
        let has_listener = self.has_listener;
        let pairs = self.config.extra_pairs();
        self.activate_and_wake_mixers();
        let need_mix = self.needs_mix();
        self.mix[..n * 2].fill(0.0);
        for node in self.group_nodes.values_mut() {
            node.buffer[..n * 2].fill(0.0);
            for lane in &mut node.lanes {
                lane.buffer[..n * 2].fill(0.0);
            }
        }
        for sidechain in self.sidechains.values_mut() {
            sidechain[..n * 2].fill(0.0);
        }
        for (pair, sidechains) in self.sidechain_lanes.iter_mut().enumerate().take(pairs) {
            sidechains.values_mut().for_each(|s| s[..n * 2].fill(0.0));
            self.mix_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
            self.listener_bypass_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
        }

        let listener_components = !self.listener_chain.filters.is_empty();
        let script_active = self.listener_filter && has_listener && callback.is_some();
        let measured_script_route = self.surround_effects && script_active;
        let measured_listener_pipeline =
            self.listener_chain_measured && script_active && listener_components;
        let listener_effects = listener_components || measured_script_route;
        if listener_effects {
            self.listener_bypass[..n * 2].fill(0.0);
        }
        let zone_on = self.zone.is_some() && need_mix;
        if zone_on {
            self.zone_input[..n * 2].fill(0.0);
            self.zone_extra.fill(0.0);
        }
        let listener_bypass_used = self.render_sources_range(
            n,
            t0,
            0,
            BLOCK * 2,
            false,
            need_mix,
            listener_effects,
            zone_on,
        );
        if self.catching_up {
            // The graph holds still while sources catch up (Mixer::advance_virtual).
            self.frames += n as u64;
            return DeferredListenerReturn::default();
        }
        #[cfg(test)]
        if need_mix {
            self.mixed_frames += n as u64;
        }
        self.render_groups_range(n, t0, false, BLOCK * 2);
        let deferred = self.render_listener_block(
            n,
            pairs,
            has_listener,
            listener_components,
            script_active,
            measured_script_route,
            measured_listener_pipeline,
            zone_on,
            listener_bypass_used,
        );
        if self.meter_enabled.load(Ordering::Relaxed) {
            let mut pk_l = 0.0_f32;
            let mut pk_r = 0.0_f32;
            for frame in self.mix[..n * 2].chunks_exact(2) {
                pk_l = pk_l.max(frame[0].abs());
                pk_r = pk_r.max(frame[1].abs());
            }
            self.master_peak_left = pk_l.max(self.master_peak_left * 0.88);
            self.master_peak_right = pk_r.max(self.master_peak_right * 0.88);
        }
        self.frames += n as u64;
        deferred
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn render_sources_range(
        &mut self,
        n: usize,
        t0: u64,
        dst_offset: usize,
        dst_stride: usize,
        into_dsp: bool,
        need_mix: bool,
        listener_effects: bool,
        zone_on: bool,
    ) -> bool {
        let out_rate = self.config.sample_rate.max(1);
        let callback = self.callback;
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let listener_paused = self.listener_paused;
        let has_listener = self.has_listener;
        let config = self.config;
        let requested_ambi_channels = MixerConfig::channels_for(self.requested_speaker_mode) as i32;
        let speakers = self.speakers;
        let pairs = config.extra_pairs();

        // Spatialize, then decide which voices are real: the most important `real_voices`.
        let spatial_epoch = self.spatial_epoch;
        let playing = &mut self.voice_priority;
        playing.clear();
        for (&handle, source) in &mut self.sources {
            if source.is_virtual {
                source.is_virtual = false;
                source.state_may_have_changed = true;
            }
            let p = &source.params;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let filter = p.has(source_flags::FILTER);
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            let has_spat_dsp = p.has(source_flags::SPATIALIZE)
                && !source.filter_only()
                && source.spatializer_dsp.is_some();
            let has_ambi_dsp = source.ambisonic_dsp.is_some();
            let s =
                if !has_spat_dsp && !has_ambi_dsp && source.cached_spatial_epoch == spatial_epoch {
                    source.spatial
                } else {
                    let mut s = source_spatial(p, &listener, config, speakers.as_ref());
                    source.spatializer_pre_attn = 1.0;
                    source.spatializer_post_attn = 1.0;
                    // A clipless OnAudioFilterRead source plays as before, without the spatializer
                    // (unmeasured, said in update_source).
                    if has_spat_dsp && let Some(dsp) = source.spatializer_dsp.as_mut() {
                        let effective_attn =
                            dsp.eval_distance_attenuation(s.distance, s.raw_attenuation);
                        let blend = s.panning.blend;
                        let blended_attn = 1.0 + (effective_attn - 1.0) * blend;
                        s.audibility = blended_attn;
                        let applies_attn = dsp.applies_distance_attenuation();
                        let post_effects = p.has(source_flags::SPATIALIZE_POST_EFFECTS)
                            && !p.has(source_flags::BYPASS_EFFECTS);
                        source.spatializer_pre_attn = if applies_attn || post_effects {
                            1.0
                        } else {
                            blended_attn
                        };
                        source.spatializer_post_attn = if applies_attn || !post_effects {
                            1.0
                        } else {
                            blended_attn
                        };
                    } else if let Some(dsp) = source.ambisonic_dsp.as_mut() {
                        let effective_attn =
                            dsp.eval_ambisonic_distance_attenuation(s.distance, s.raw_attenuation);
                        let blend = s.panning.blend;
                        s.audibility = 1.0 + (effective_attn - 1.0) * blend;
                    } else {
                        source.cached_spatial_epoch = spatial_epoch;
                    }
                    source.spatial = s;
                    s
                };
            if source.active() {
                playing.push((handle, p.priority, s.audibility * p.volume));
            }
        }
        if playing.len() > config.real_voices {
            // Partition only: the total ordering selects the same real voices without a
            // full sort or a render-thread allocation. Source summation order is unchanged.
            playing.select_nth_unstable_by(config.real_voices, |a, b| {
                a.1.cmp(&b.1).then(b.2.total_cmp(&a.2)).then(a.0.cmp(&b.0))
            });
            for &(handle, _, _) in &playing[config.real_voices..] {
                let source = self.sources.get_mut(&handle).unwrap();
                if !source.is_virtual {
                    source.is_virtual = true;
                    source.state_may_have_changed = true;
                }
            }
        }

        let mut listener_bypass_used = false;
        let zone_id = self.zone.as_ref().map_or(0, |zone| zone.id);
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let listener_matrix = self.listener_matrix;
        let Self {
            sources,
            clip_store,
            groups,
            group_nodes,
            mix,
            dsp_mix,
            source_buffer,
            listener_bypass,
            dsp_listener_bypass,
            zone_input,
            dsp_zone_input,
            zone_extra,
            dsp_zone_extra,
            surround_effects,
            mix_extra,
            dsp_mix_extra,
            listener_bypass_extra,
            dsp_listener_bypass_extra,
            source_extra,
            ..
        } = self;
        let mix = if into_dsp { dsp_mix } else { mix };
        let mix_extra = if into_dsp { dsp_mix_extra } else { mix_extra };
        let listener_bypass = if into_dsp {
            dsp_listener_bypass
        } else {
            listener_bypass
        };
        let listener_bypass_extra = if into_dsp {
            dsp_listener_bypass_extra
        } else {
            listener_bypass_extra
        };
        let zone_input = if into_dsp { dsp_zone_input } else { zone_input };
        let zone_extra = if into_dsp { dsp_zone_extra } else { zone_extra };
        for (&handle, source) in sources.iter_mut() {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let filter_only = source.filter_only();
            // Native (tests/projects/audioreverb, AudioReverbFilter): after the last voice ends,
            // the components run on to the end of the next DSP buffer, then their tail is cut
            // and the next playback starts them empty.
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            let voices_running = source
                .main
                .as_ref()
                .is_some_and(|v| v.submitted && !v.paused)
                || source.one_shots.iter().any(|v| v.submitted && !v.paused);
            // A spatializer's or decoder's buffer, computed a DSP buffer at a time, plays out to
            // its end even after the ambisonic/spatialized voice finishes or while an unsubmitted
            // one-shot awaits frame-end submission; a Pause() keeps the queued buffer intact.
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let plugin_queued = has_queued && !source.filter_paused;
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                source.chain_tail = None;
                if !filter {
                    source.filtered.clear();
                    source.filtered_offset = 0;
                }
                if !source.components_stopped {
                    source.reset_chains();
                }
                continue;
            }
            if listener_paused && flags & source_flags::IGNORE_LISTENER_PAUSE == 0 {
                continue;
            }
            let group = match source.params.group {
                0 => Group {
                    gain: 1.0,
                    pitch: 1.0,
                },
                g => groups.get(&g).copied().unwrap_or(Group {
                    gain: 1.0,
                    pitch: 1.0,
                }),
            };
            let s = source.spatial;
            let routed = group_nodes.contains_key(&source.params.group);
            let mut volume = source.params.volume.max(0.0) * if routed { 1.0 } else { group.gain };
            if flags & source_flags::MUTE != 0 || !has_listener {
                volume = 0.0;
            }
            if flags & source_flags::IGNORE_LISTENER_VOLUME == 0 {
                volume *= listener_volume;
            }
            let pitch = PlaybackPitch {
                source: source.params.pitch,
                group: group.pitch,
                doppler: s.pitch,
            };
            let has_spat =
                source.spatializer_dsp.is_some() && flags & source_flags::SPATIALIZE != 0;
            let has_ambi = source.ambisonic_dsp.is_some()
                && source.main.as_ref().is_some_and(|v| {
                    clip_store
                        .read()
                        .unwrap_or_else(|e| e.into_inner())
                        .clips
                        .get(&v.clip)
                        .is_some_and(|c| c.ambisonic)
                });
            let wants_samples = need_mix
                || filter
                || has_spat
                || has_ambi
                || source.output.is_some()
                || flags & source_flags::KEEP_OUTPUT != 0;
            let audible = wants_samples && !source.is_virtual;
            let looping = flags & source_flags::LOOP != 0;
            let layout = config.output_channels();
            let gains =
                source_voice_gains(source, &s, volume, config, speakers, multichannel_voices);
            let dsp_frames = config.buffer_size.max(1) as u64;
            source.completion_frontier = (t0 + n as u64).div_ceil(dsp_frames) * dsp_frames;
            if !audible && is_simple_unheard_source(source, filter, has_queued, tail) {
                let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                advance_unheard_source_voices(
                    source,
                    &store.clips,
                    n,
                    t0,
                    dsp_frames,
                    pitch,
                    out_rate,
                    &gains,
                    looping,
                    stream_completion,
                );
                continue;
            }
            let buffer = &mut source_buffer[..n * 2];
            buffer.fill(0.0);
            // The layout's channels beyond the front pair, beside `buffer`.
            for pair in 0..pairs {
                source_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
            }
            let mut lanes = (pairs > 0).then(|| Lanes {
                samples: &mut source_extra[..],
                stride: BLOCK * 2,
                offset: 0,
                channels: config.output_channels().saturating_sub(2),
            });
            let generator = filter_only;
            // `AudioSource.bypassEffects`: "Applied from filter components or global listener
            // filters". A paused or not yet submitted source does not advance its components.
            let bypass = flags & source_flags::BYPASS_EFFECTS != 0;
            let separate_return = bypass && flags & source_flags::SPATIAL_STEREO != 0;
            // Inactive components hold their state and silence every unit above them.
            // Unity 6000.0.71f1, tests/projects/audiodistortion live bypass controls.
            let inactive = separate_return && flags & source_flags::COMPONENTS_INACTIVE != 0;
            let last_active = inactive && flags & source_flags::LAST_COMPONENT_ACTIVE != 0;
            let mut decoded_start: Option<usize> = None;
            if generator {
                // The main generator receives zeros. One-shots retain their own gain
                // and are accumulated downstream of its callback/read-ahead queue.
                if source
                    .main
                    .as_ref()
                    .is_some_and(|v| v.submitted && !v.paused)
                {
                    source.generator.render(
                        handle,
                        buffer,
                        lanes.as_mut(),
                        config.buffer_size.max(1) as usize,
                        layout,
                        callback,
                    );
                    if flags & source_flags::SPATIAL_STEREO != 0 {
                        // Generated channels retain their channel positions; source volume and
                        // distance gain precede the downstream components.
                        source.scale_generator(buffer, lanes.as_mut(), volume * s.audibility);
                    }
                }
                let mut dry = if separate_return {
                    std::mem::take(&mut source.bypass_dry)
                } else {
                    Vec::new()
                };
                if separate_return {
                    dry[..n * 2].fill(0.0);
                }
                let _ = render_source_voices(
                    source,
                    clip_store,
                    if separate_return {
                        &mut dry[..n * 2]
                    } else {
                        buffer
                    },
                    n,
                    t0,
                    pitch,
                    out_rate,
                    gains,
                    looping,
                    audible,
                    stream_completion,
                    callback,
                    None,
                    // The extra pairs' voices join the generated audio on either route.
                    lanes.as_mut(),
                );
                // Components below the generating script (none may sit above it). Unbound's
                // choice (unmeasured): they also process the source's one-shots.
                if separate_return {
                    for (sample, dry) in buffer.iter_mut().zip(&dry) {
                        *sample += *dry;
                    }
                    source.bypass_dry = dry;
                    // The generated audio is on the dry route; active components run on silence.
                    if voices_running && (!inactive || last_active) {
                        source.run_bypassed_components(
                            buffer,
                            lanes.as_mut(),
                            Some(filter_stage::AFTER_SCRIPTS),
                            last_active,
                        );
                    }
                } else if voices_running {
                    source.process_components(
                        buffer,
                        lanes.as_mut(),
                        Some(filter_stage::AFTER_SCRIPTS),
                        bypass,
                        false,
                    );
                }
            } else if filter || has_spat || has_ambi || has_queued {
                if filter
                    && (source
                        .main
                        .as_ref()
                        .is_some_and(|v| v.submitted && !v.paused)
                        || source.one_shots.iter().any(|v| v.submitted && !v.paused))
                {
                    source.filter_started = true;
                }
                let run_dsp_queue = (filter && source.filter_started && !source.filter_paused)
                    || ((has_spat || has_ambi)
                        && (voices_running || (tail && !source.filter_paused)))
                    || plugin_queued;
                if run_dsp_queue {
                    let length = config.buffer_size.max(1) as usize * 2;
                    let dsp_frames_usize = length / 2;
                    let mut written = 0;
                    while written < buffer.len() {
                        if source.filtered.len() != length || source.filtered_offset == length {
                            let block_t0 = t0 + (written / 2) as u64;
                            let voices_live = source.main.is_some() || !source.one_shots.is_empty();
                            let voices_running_now = source
                                .main
                                .as_ref()
                                .is_some_and(|v| v.submitted && !v.paused)
                                || source.one_shots.iter().any(|v| v.submitted && !v.paused);
                            let live_tail =
                                !voices_live && source.chain_tail.is_some_and(|end| block_t0 < end);
                            let ambi_live = source.ambisonic_dsp.is_some()
                                && source.main.as_ref().is_some_and(|v| {
                                    clip_store
                                        .read()
                                        .unwrap_or_else(|e| e.into_inner())
                                        .clips
                                        .get(&v.clip)
                                        .is_some_and(|c| c.ambisonic)
                                });
                            if !filter && !has_spat && !ambi_live {
                                // The queued plugin buffer finished draining; hand any remaining
                                // running non-plugin voices or component tail in this chunk to the
                                // decoded path without dropping frames.
                                source.filtered.clear();
                                source.filtered_offset = 0;
                                if voices_running_now || live_tail {
                                    decoded_start = Some(written / 2);
                                }
                                break;
                            }
                            if !filter && !voices_running_now && !live_tail {
                                // The plugin's last buffer has played: the rest of this chunk
                                // is silent and the next playback starts a buffer of its own.
                                source.filtered.clear();
                                source.filtered_offset = 0;
                                break;
                            }
                            let had_voices = voices_running_now;
                            let mut input = std::mem::take(&mut source.filtered);
                            input.resize(length, 0.0);
                            input.fill(0.0);
                            // The extra channel pairs' queue: one buffer length per pair.
                            let mut queue = std::mem::take(&mut source.filtered_extra);
                            queue.resize(pairs * length, 0.0);
                            queue.fill(0.0);
                            source.completion_frontier = t0 + (written + length) as u64 / 2;
                            let dsp_state_flags = plugin::state_flags::IS_PLAYING
                                | if flags & source_flags::MUTE != 0 {
                                    plugin::state_flags::IS_MUTED
                                } else {
                                    0
                                };
                            let eff_listener_matrix = if has_listener {
                                listener_matrix
                            } else {
                                source.params.source_matrix
                            };
                            if ambi_live {
                                let ambi_ch = source
                                    .main
                                    .as_ref()
                                    .and_then(|v| {
                                        clip_store
                                            .read()
                                            .unwrap_or_else(|e| e.into_inner())
                                            .clips
                                            .get(&v.clip)
                                            .map(|c| c.channels)
                                    })
                                    .unwrap_or(0)
                                    .min(MAX_INPUT_CHANNELS);
                                let ambi_out_ch = ambi_ch;
                                let in_len = dsp_frames_usize * ambi_ch;
                                let out_len = dsp_frames_usize * ambi_out_ch;
                                if ambi_ch > 0 {
                                    if source.ambi_in.len() < in_len {
                                        source.ambi_in.resize(in_len, 0.0);
                                    }
                                    if source.ambi_out.len() < out_len {
                                        source.ambi_out.resize(out_len, 0.0);
                                    }
                                    source.ambi_in[..in_len].fill(0.0);
                                    source.ambi_out[..out_len].fill(0.0);
                                    let measured_resampling =
                                        source.params.has(source_flags::DECODED_RESAMPLING);
                                    let measured_matrix =
                                        source.params.has(source_flags::SPATIAL_STEREO);
                                    for block in 0..dsp_frames_usize.div_ceil(BLOCK) {
                                        let f_start = block * BLOCK;
                                        let f_count = BLOCK.min(dsp_frames_usize - f_start);
                                        let sub_out = &mut source.ambi_in
                                            [f_start * ambi_ch..(f_start + f_count) * ambi_ch];
                                        if let Some(main) = &mut source.main
                                            && let Some(_end) = render_ambisonic_voice_locked(
                                                main,
                                                clip_store,
                                                f_count,
                                                block_t0 + f_start as u64,
                                                pitch,
                                                stream_completion,
                                                out_rate,
                                                looping,
                                                measured_resampling,
                                                measured_matrix,
                                                audible.then_some(sub_out),
                                                callback,
                                            )
                                        {
                                            let end_position = if stream_completion {
                                                let store = clip_store
                                                    .read()
                                                    .unwrap_or_else(|e| e.into_inner());
                                                main.completion_position(
                                                    store.clips.get(&main.clip),
                                                )
                                            } else {
                                                main.position
                                            };
                                            source.pending_position = if source.component_playback {
                                                end_position
                                            } else {
                                                0.0
                                            };
                                            if source.component_playback {
                                                source.completed_main = Some(CompletedVoice {
                                                    end: source.completion_frontier,
                                                    stream_token: main.stream_token,
                                                    stream_released: false,
                                                    rejected: false,
                                                });
                                            }
                                            source.main = None;
                                        }
                                    }
                                    if audible && let Some(ambi_dsp) = source.ambisonic_dsp.as_mut()
                                    {
                                        if let Some(data) = ambi_dsp.ambisonic_data_mut() {
                                            data.listenermatrix = eff_listener_matrix;
                                            data.sourcematrix = source.params.source_matrix;
                                            data.spatialblend = s.panning.blend;
                                            data.reverbzonemix = source.params.reverb_zone_mix;
                                            data.spread = s.panning.spread;
                                            data.stereopan = source.params.pan_stereo;
                                            data.ambisonic_out_channels = requested_ambi_channels;
                                            data.volume = if flags & source_flags::MUTE != 0 {
                                                0.0
                                            } else {
                                                source.params.volume.max(0.0)
                                            };
                                        }
                                        let _ = ambi_dsp.process(
                                            &mut source.ambi_in[..in_len],
                                            &mut source.ambi_out[..out_len],
                                            dsp_frames_usize as u32,
                                            ambi_ch as i32,
                                            ambi_out_ch as i32,
                                            block_t0,
                                            dsp_state_flags,
                                        );
                                        let channel_vol = volume
                                            * if has_spat {
                                                source.spatializer_pre_attn
                                            } else if ambi_dsp.applies_distance_attenuation() {
                                                1.0
                                            } else {
                                                s.audibility
                                            };
                                        let ambi_inputs = Inputs {
                                            mode: config.speaker_mode,
                                            speakers,
                                            panning: spatial::Panning::FLAT,
                                            pan: 0.0,
                                            volume: channel_vol,
                                            zero_quad_lfe: true,
                                        };
                                        let (mat, entries) = ambi_inputs.matrix(ambi_out_ch);
                                        let out_lanes = if ambi_out_ch > 0 {
                                            entries / ambi_out_ch
                                        } else {
                                            0
                                        };
                                        for f in 0..dsp_frames_usize {
                                            let base = f * ambi_out_ch;
                                            if out_lanes >= 2 {
                                                let mut l = 0.0f32;
                                                let mut r = 0.0f32;
                                                for i in 0..ambi_out_ch {
                                                    let sample = source.ambi_out[base + i];
                                                    l += sample * mat[i];
                                                    r += sample * mat[ambi_out_ch + i];
                                                }
                                                input[f * 2] += l;
                                                input[f * 2 + 1] += r;
                                                if pairs > 0 {
                                                    for c in 2..layout.min(out_lanes) {
                                                        let mut acc = 0.0f32;
                                                        let row = c * ambi_out_ch;
                                                        for i in 0..ambi_out_ch {
                                                            acc += source.ambi_out[base + i]
                                                                * mat[row + i];
                                                        }
                                                        let pair = (c - 2) / 2;
                                                        let lane_idx =
                                                            pair * length + f * 2 + ((c - 2) % 2);
                                                        queue[lane_idx] += acc;
                                                    }
                                                }
                                            } else {
                                                input[f * 2] += source.ambi_out[base] * channel_vol;
                                                input[f * 2 + 1] += if ambi_out_ch > 1 {
                                                    source.ambi_out[base + 1]
                                                } else {
                                                    source.ambi_out[base]
                                                } * channel_vol;
                                            }
                                        }
                                    }
                                }
                                if !source.one_shots.is_empty() {
                                    for (block, chunk) in input.chunks_mut(BLOCK * 2).enumerate() {
                                        let mut chunk_lanes = (pairs > 0).then(|| Lanes {
                                            samples: &mut queue[..],
                                            stride: length,
                                            offset: block * BLOCK * 2,
                                            channels: layout - 2,
                                        });
                                        let _ = render_one_shot_voices(
                                            source,
                                            clip_store,
                                            chunk,
                                            chunk.len() / 2,
                                            block_t0 + (block * BLOCK) as u64,
                                            pitch,
                                            out_rate,
                                            gains,
                                            audible,
                                            stream_completion,
                                            callback,
                                            None,
                                            chunk_lanes.as_mut(),
                                        );
                                    }
                                }
                            } else {
                                let render_gains = if has_spat {
                                    let g = volume * source.spatializer_pre_attn;
                                    let flat = spatial::Panning::FLAT;
                                    let mut sg = if config.speaker_mode == speaker_mode::MONO {
                                        let mg = spatial::MonoGains::new(0.0, &flat, true);
                                        VoiceGains::mono_output(&mg, g)
                                    } else if let Some(ref spk) = speakers {
                                        let sur = spatial::surround(spk, 0.0, &flat, false);
                                        VoiceGains::surround(&sur, g, layout)
                                    } else {
                                        let mono = std::f32::consts::FRAC_1_SQRT_2 * g;
                                        VoiceGains::stereo(
                                            [g, 0.0, 0.0, g],
                                            Some([mono, 0.0, 0.0, mono]),
                                            None,
                                        )
                                    };
                                    sg.input_mode = gains.input_mode;
                                    sg.inputs = Inputs {
                                        mode: config.speaker_mode,
                                        speakers,
                                        panning: flat,
                                        pan: 0.0,
                                        volume: g,
                                        zero_quad_lfe: true,
                                    };
                                    sg
                                } else {
                                    gains
                                };
                                // Keep voice ramps and interpolation in their existing DSP chunks.
                                for (block, chunk) in input.chunks_mut(BLOCK * 2).enumerate() {
                                    let mut chunk_lanes = (pairs > 0).then(|| Lanes {
                                        samples: &mut queue[..],
                                        stride: length,
                                        offset: block * BLOCK * 2,
                                        channels: layout - 2,
                                    });
                                    let _ = render_source_voices(
                                        source,
                                        clip_store,
                                        chunk,
                                        chunk.len() / 2,
                                        block_t0 + (block * BLOCK) as u64,
                                        pitch,
                                        out_rate,
                                        render_gains,
                                        looping,
                                        audible,
                                        stream_completion,
                                        callback,
                                        None,
                                        chunk_lanes.as_mut(),
                                    );
                                }
                            }
                            // The components run on to the end of the DSP buffer after the one
                            // in which the last voice ended, as on the decoded path
                            // (tests/projects/audioreverb).
                            if had_voices
                                && source.main.is_none()
                                && source.one_shots.is_empty()
                                && !source.chain.filters.is_empty()
                            {
                                source.chain_tail = Some(block_t0 + 2 * dsp_frames);
                            }
                            let frames = length / 2;
                            let mut queued = (pairs > 0).then(|| Lanes {
                                samples: &mut queue[..],
                                stride: length,
                                offset: 0,
                                channels: layout - 2,
                            });
                            let spat_post = has_spat
                                && flags & source_flags::SPATIALIZE_POST_EFFECTS != 0
                                && !bypass;
                            if has_spat && !spat_post && audible {
                                run_source_spatializer(
                                    source,
                                    &mut input,
                                    queued.as_mut(),
                                    dsp_frames_usize,
                                    layout,
                                    false,
                                    eff_listener_matrix,
                                    s.panning,
                                    block_t0,
                                    dsp_state_flags,
                                );
                            }
                            // Bypass keeps the voice on its dry route and supplies silence to
                            // the separate script return. A clipless script remains a generator.
                            // Unity 6000.0.71f1, tests/projects/audiodistortion scripted controls.
                            if separate_return {
                                source.begin_bypass(&mut input);
                                source.bypass_lanes(queued.as_mut(), frames, true);
                            }
                            // The Inspector order is the processing order: components above
                            // the scripts, the scripts, then the components below them. With
                            // inactive components, scripts run (on silence) only below them.
                            // A last component that stays active runs on what reaches it: the
                            // scripts' output when it is their only follower, else silence.
                            let after = source
                                .chain
                                .filters
                                .iter()
                                .filter(|f| f.stage == filter_stage::AFTER_SCRIPTS);
                            let after_count = after.count();
                            let below_inactive =
                                inactive && after_count > 0 && !(last_active && after_count == 1);
                            if !inactive {
                                let bypass = bypass && !separate_return;
                                let stage = Some(filter_stage::BEFORE_SCRIPTS);
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    bypass,
                                    false,
                                );
                            }
                            if filter && let Some(cb) = callback.filter(|_| !below_inactive) {
                                call_in_layout(
                                    cb,
                                    callback::SOURCE_FILTER,
                                    handle,
                                    &mut input,
                                    queued.as_mut(),
                                    layout,
                                    &mut source.layout_scratch,
                                );
                            }
                            let stage = Some(filter_stage::AFTER_SCRIPTS);
                            if !inactive {
                                let bypass = bypass && !separate_return;
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    bypass,
                                    false,
                                );
                            } else if last_active && after_count > 0 {
                                if after_count > 1 {
                                    input.fill(0.0);
                                    if let Some(queued) = queued.as_mut() {
                                        queued.samples.fill(0.0);
                                    }
                                }
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    false,
                                    true,
                                );
                            }
                            if separate_return {
                                source.end_bypass(&mut input);
                                source.bypass_lanes(queued.as_mut(), frames, false);
                            }
                            if has_spat && spat_post && audible {
                                run_source_spatializer(
                                    source,
                                    &mut input,
                                    queued.as_mut(),
                                    dsp_frames_usize,
                                    layout,
                                    true,
                                    eff_listener_matrix,
                                    s.panning,
                                    block_t0,
                                    dsp_state_flags,
                                );
                            }
                            source.filtered = input;
                            source.filtered_extra = queue;
                            source.filtered_offset = 0;
                        }
                        let count = (buffer.len() - written).min(length - source.filtered_offset);
                        buffer[written..written + count].copy_from_slice(
                            &source.filtered
                                [source.filtered_offset..source.filtered_offset + count],
                        );
                        if let Some(lanes) = lanes.as_mut() {
                            for pair in 0..pairs {
                                let from = pair * length + source.filtered_offset;
                                let to = pair * BLOCK * 2 + written;
                                lanes.samples[to..to + count]
                                    .copy_from_slice(&source.filtered_extra[from..from + count]);
                            }
                        }
                        source.filtered_offset += count;
                        written += count;
                    }
                    let ambi_live_now = source.ambisonic_dsp.is_some()
                        && source.main.as_ref().is_some_and(|v| {
                            clip_store
                                .read()
                                .unwrap_or_else(|e| e.into_inner())
                                .clips
                                .get(&v.clip)
                                .is_some_and(|c| c.ambisonic)
                        });
                    if !filter
                        && !has_spat
                        && !ambi_live_now
                        && source.filtered_offset >= source.filtered.len()
                    {
                        source.filtered.clear();
                        source.filtered_offset = 0;
                    }
                    if !filter
                        && decoded_start.is_none()
                        && flags & source_flags::COMPONENT_FILTER_TAIL != 0
                        && let Some(end) = source.chain_tail
                        && source.main.is_none()
                        && source.one_shots.is_empty()
                        && source.filtered_offset >= source.filtered.len()
                        && t0 + n as u64 >= end
                    {
                        source.reset_chains();
                        source.chain_tail = None;
                        source.filtered.clear();
                        source.filtered_offset = 0;
                    }
                } else if source.filter_paused
                    && let Some(end) = &mut source.chain_tail
                {
                    *end = end.saturating_add(n as u64);
                }
            } else {
                decoded_start = Some(0);
            }
            if let Some(start) = decoded_start {
                let rem_n = n - start;
                let rem_t0 = t0 + start as u64;
                let rem_buf = &mut buffer[start * 2..n * 2];
                let mut rem_lanes = lanes.as_mut().map(|l| l.advanced(start));
                let rem_voices_running = source
                    .main
                    .as_ref()
                    .is_some_and(|v| v.submitted && !v.paused)
                    || source.one_shots.iter().any(|v| v.submitted && !v.paused);
                let rem_tail = !(source.main.is_some() || !source.one_shots.is_empty())
                    && source.chain_tail.is_some_and(|end| rem_t0 < end);
                let mut zone_send = ZoneSend {
                    return_id: zone_id,
                    samples: &mut zone_input[(dst_offset + start) * 2..(dst_offset + n) * 2],
                    extra: (*surround_effects && pairs > 0).then(|| Lanes {
                        samples: zone_extra,
                        stride: dst_stride,
                        offset: (dst_offset + start) * 2,
                        channels: layout - 2,
                    }),
                    gain: source.params.reverb_zone_mix,
                    buffer_size: dsp_frames,
                };
                let measured_send = zone_on && flags & source_flags::ZONE_VOICE_SEND != 0;
                let finished_at = render_source_voices(
                    source,
                    clip_store,
                    rem_buf,
                    rem_n,
                    rem_t0,
                    pitch,
                    out_rate,
                    gains,
                    looping,
                    audible,
                    stream_completion,
                    callback,
                    measured_send.then_some(&mut zone_send),
                    rem_lanes.as_mut(),
                );
                if rem_voices_running
                    && source.main.is_none()
                    && source.one_shots.is_empty()
                    && !source.chain.filters.is_empty()
                {
                    let frontier = if flags & source_flags::COMPONENT_FILTER_TAIL != 0 {
                        // Device periods may straddle a DSP boundary. Round the last voice's
                        // actual ending sample, not the end of the containing render chunk.
                        finished_at.unwrap_or(rem_t0).div_ceil(dsp_frames) * dsp_frames
                    } else {
                        source.completion_frontier
                    };
                    source.chain_tail = Some(frontier + dsp_frames);
                }
                // Unbound's choice (unmeasured): components see the source's voices after its
                // volume, mute and panning, the signal OnAudioFilterRead receives here.
                if rem_voices_running || rem_tail {
                    if !separate_return {
                        source.process_components(rem_buf, rem_lanes.as_mut(), None, bypass, false);
                    } else if !inactive || last_active {
                        source.run_bypassed_components(
                            rem_buf,
                            rem_lanes.as_mut(),
                            None,
                            last_active,
                        );
                    }
                }
                if let Some(end) = source.chain_tail.filter(|_| rem_tail) {
                    let keep = (end.saturating_sub(rem_t0) as usize).min(rem_n);
                    rem_buf[keep * 2..].fill(0.0);
                    if let Some(lanes) = rem_lanes.as_mut() {
                        for pair in 0..pairs {
                            lanes.pair(pair, rem_n)[keep * 2..].fill(0.0);
                        }
                    }
                    if flags & source_flags::COMPONENT_FILTER_TAIL != 0
                        && rem_t0 + rem_n as u64 >= end
                    {
                        source.reset_chains();
                        source.chain_tail = None;
                    }
                }
            }
            if let Some(ring) = &mut source.output {
                ring.push(buffer);
            }
            // Scripted sources and unmeasured releases retain their earlier send placement.
            // Decoded voices on the measured profile have already sent before components.
            let send = source.params.reverb_zone_mix;
            let send_frames = match decoded_start {
                None => n,
                Some(_) if flags & source_flags::ZONE_VOICE_SEND == 0 => n,
                Some(start) => start,
            };
            if zone_on && send > 0.0 && send_frames > 0 {
                let send_samples = send_frames * 2;
                let dst_base = dst_offset * 2;
                for (z, b) in zone_input[dst_base..dst_base + send_samples]
                    .iter_mut()
                    .zip(buffer[..send_samples].iter())
                {
                    *z += *b * send;
                }
                if *surround_effects && let Some(lanes) = lanes.as_mut() {
                    for pair in 0..pairs {
                        let target = &mut zone_extra[pair * dst_stride + dst_base
                            ..pair * dst_stride + dst_base + send_samples];
                        for (z, b) in target.iter_mut().zip(lanes.pair(pair, send_frames).iter()) {
                            *z += *b * send;
                        }
                    }
                }
            }
            if need_mix || filter {
                // The managed packet selects the release's listener-bypass rule. Mixer
                // routing joins the final mix and cannot skip the listener's shared chain.
                let bypass_listener =
                    listener_effects && flags & source_flags::BYPASS_LISTENER_EFFECTS != 0;
                let dst_base = dst_offset * 2;
                let dst_end = dst_base + n * 2;
                let unrouted = if bypass_listener {
                    &mut listener_bypass[dst_base..dst_end]
                } else {
                    &mut mix[dst_base..dst_end]
                };
                let mut node = group_nodes.get_mut(&source.params.group);
                listener_bypass_used |= bypass_listener && node.is_none();
                if let Some(lanes) = lanes.as_mut() {
                    for pair in 0..pairs {
                        let range = pair * dst_stride + dst_base..pair * dst_stride + dst_end;
                        let to = if let Some(node) = node.as_deref_mut() {
                            &mut node.lanes[pair].buffer[dst_base..dst_end]
                        } else if bypass_listener {
                            &mut listener_bypass_extra[range]
                        } else {
                            &mut mix_extra[range]
                        };
                        for (m, b) in to.iter_mut().zip(lanes.pair(pair, n).iter()) {
                            *m += *b;
                        }
                    }
                }
                let target = node.map_or(unrouted, |node| &mut node.buffer[dst_base..dst_end]);
                for (m, b) in target.iter_mut().zip(buffer.iter()) {
                    *m += *b;
                }
            }
        }
        listener_bypass_used
    }
}
