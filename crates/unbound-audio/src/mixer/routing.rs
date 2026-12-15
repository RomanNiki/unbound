use super::*;

/// A mixer group's effective level (its volume chain down to the master, mute and solo).
#[derive(Debug, Clone, Copy)]
pub struct Group {
    pub gain: f32,
    pub pitch: f32,
}

pub(super) struct SavedVoiceState {
    pub(super) source: u64,
    pub(super) one_shot: Option<usize>,
    pub(super) position: f64,
    pub(super) matrix: Matrix,
    pub(super) fresh: bool,
    pub(super) fade_frames: u32,
    pub(super) fade_delta: Matrix,
    pub(super) fade_matrix: Matrix,
    pub(super) rendered: bool,
    pub(super) pitch: PlaybackPitch,
    pub(super) target: Matrix,
    pub(super) entries: usize,
    pub(super) looping: bool,
    pub(super) measured_resampling: bool,
    pub(super) measured_matrix: bool,
}

pub(super) struct SavedGroupState {
    pub(super) handle: u64,
    pub(super) rendered: usize,
    pub(super) last_active: u64,
    pub(super) energy: f64,
}

pub(super) struct SavedEffectState {
    pub(super) group: u64,
    pub(super) lane: Option<usize>,
    pub(super) index: usize,
    pub(super) frames: u64,
    pub(super) ramp_position: u32,
}

/// Children before their parents, and a group with a Send before the group of its target unit;
/// otherwise deeper groups first, then by handle, so independent sums stay deterministic. A
/// cycle through sends fails: the Editor refuses one and Native's order for it is unmeasured.
pub(super) fn processing_order(specs: &HashMap<u64, &GroupSpec>) -> anyhow::Result<Vec<u64>> {
    let depth = |h: u64| {
        let mut d = 0;
        let mut p = h;
        while let Some(spec) = specs.get(&p) {
            d += 1;
            p = spec.parent;
            if p == 0 || d > specs.len() {
                break;
            }
        }
        d
    };
    let mut order: Vec<u64> = specs.keys().copied().collect();
    order.sort_by_key(|h| (std::cmp::Reverse(depth(*h)), *h));
    let owner: HashMap<&str, u64> = specs
        .iter()
        .flat_map(|(h, spec)| spec.effects.iter().map(move |e| (e.id.as_str(), *h)))
        .collect();
    let mut before: HashMap<u64, Vec<u64>> = HashMap::new();
    for (&h, spec) in specs {
        if specs.contains_key(&spec.parent) {
            before.entry(spec.parent).or_default().push(h);
        }
        for target in spec.effects.iter().filter_map(|e| e.send_target.as_deref()) {
            if let Some(&group) = owner.get(target) {
                before.entry(group).or_default().push(h);
            }
        }
    }
    // The depth order already satisfies the parent edges, so this keeps it unless a send
    // requires a later group first.
    let mut done = HashSet::new();
    let mut result = Vec::with_capacity(order.len());
    while result.len() < order.len() {
        let next = order.iter().copied().find(|h| {
            !done.contains(h)
                && before
                    .get(h)
                    .is_none_or(|b| b.iter().all(|d| done.contains(d)))
        });
        let Some(next) = next else {
            anyhow::bail!("cyclic AudioMixer send routing");
        };
        done.insert(next);
        result.push(next);
    }
    Ok(result)
}

impl Mixer {
    pub fn update_group(&mut self, handle: u64, gain: f32, pitch: f32) {
        self.groups.insert(handle, Group { gain, pitch });
    }

    /// Updates routing and parameters without discarding the filters' delay lines.
    pub fn configure_group(&mut self, spec: GroupSpec) -> anyhow::Result<()> {
        if let Some(node) = self
            .group_nodes
            .get(&spec.handle)
            .filter(|n| n.rendered > 0)
        {
            fn static_wet_effects(group: &GroupSpec) -> impl Iterator<Item = (usize, &EffectSpec)> {
                group.effects.iter().enumerate().filter(|(_, effect)| {
                    effect.mix_level.is_some()
                        && EffectKind::parse(&effect.kind).is_some_and(EffectKind::static_wet)
                })
            }
            let previous_wet_count = static_wet_effects(&node.spec).count();
            let next_wet_count = static_wet_effects(&spec).count();
            anyhow::ensure!(
                (previous_wet_count == 0 && next_wet_count == 0)
                    || (previous_wet_count == next_wet_count
                        && static_wet_effects(&node.spec)
                            .zip(static_wet_effects(&spec))
                            .all(|((i, previous), (j, next))| i == j
                                && previous.static_wet_settings_match(next))
                        && node.spec.bypass == spec.bypass),
                "AudioMixer wet mixing live parameter, placement and bypass changes are unmeasured"
            );
            for kind in EffectKind::TRANSITION_LIMITED {
                fn units(
                    group: &GroupSpec,
                    kind: EffectKind,
                ) -> impl Iterator<Item = (usize, &EffectSpec)> {
                    group.effects.iter().enumerate().filter(move |(_, e)| {
                        e.kind == kind.name()
                            && (kind.layout_limited() || e.effect_transitions_measured)
                    })
                }
                let mut previous = units(&node.spec, kind);
                let mut next = units(&spec, kind);
                let counts_match = units(&node.spec, kind).count() == units(&spec, kind).count();
                let same = previous
                    .by_ref()
                    .zip(next.by_ref())
                    .all(|((i, a), (j, b))| {
                        i == j && a.live_identity_matches(b) && a.kernel_settings_match(b)
                    });
                anyhow::ensure!(
                    counts_match
                        && same
                        && (units(&node.spec, kind).next().is_none()
                            || node.spec.bypass == spec.bypass),
                    "AudioMixer {} live parameter, placement and bypass changes are unmeasured",
                    kind.name()
                );
            }
        }
        anyhow::ensure!(
            spec.suspend_threshold.is_finite() && spec.suspend_threshold >= 0.0,
            "invalid AudioMixer suspension threshold"
        );
        for effect in &spec.effects {
            effect.validate_in_group_with_plugins(
                &self.config,
                spec.bypass,
                Some(&self.plugins),
            )?;
        }
        let mut parent = spec.parent;
        for _ in 0..=self.group_nodes.len() {
            anyhow::ensure!(parent != spec.handle, "cyclic AudioMixer group routing");
            parent = self.group_nodes.get(&parent).map_or(0, |n| n.spec.parent);
            if parent == 0 {
                break;
            }
        }
        let handle = spec.handle;
        if self
            .group_nodes
            .get(&handle)
            .is_some_and(|node| node.spec == spec)
        {
            return Ok(());
        }
        let mut specs: HashMap<u64, &GroupSpec> = self
            .group_nodes
            .iter()
            .map(|(h, n)| (*h, &n.spec))
            .collect();
        specs.insert(handle, &spec);
        let order = processing_order(&specs)?;
        let targets: Vec<String> = spec
            .effects
            .iter()
            .filter_map(|e| e.send_target.clone())
            .collect();
        let group_buf_len = self.group_buffer_frames() * 2;
        let node = self.group_nodes.entry(handle).or_insert_with(|| GroupNode {
            spec: spec.clone(),
            rendered: 0,
            input_fade: false,
            effects: Vec::new(),
            buffer: vec![0.0; group_buf_len],
            lanes: Vec::new(),
            suspended: false,
            last_active: self.frames,
            energy: 0.0,
            peak_left: 0.0,
            peak_right: 0.0,
        });
        node.update(spec, &self.config, Some(&self.plugins))?;
        self.warn_surround_reverb();
        for target in targets {
            for lane in &mut self.sidechain_lanes {
                lane.entry(target.clone())
                    .or_insert_with(|| vec![0.0; group_buf_len]);
            }
            self.sidechains
                .entry(target)
                .or_insert_with(|| vec![0.0; group_buf_len]);
        }
        self.group_order = order;
        self.root_mixers.clear();
        for (&root_handle, node) in &self.group_nodes {
            if node.spec.mixer == root_handle {
                self.root_mixers.push(root_handle);
            }
        }
        self.ensure_dsp_buffers();
        self.active_roots.reserve(
            self.group_nodes
                .len()
                .saturating_sub(self.active_roots.len()),
        );
        self.activated_mixers.reserve(
            self.group_nodes
                .len()
                .saturating_sub(self.activated_mixers.len()),
        );
        Ok(())
    }

    /// Unity 6000.0.71f1 observes suspension on audio updates, using the rendered DSP clock.
    /// Burst renders and no-render updates in tests/projects/mixersuspend constrain both clocks.
    pub fn update_suspension(&mut self) {
        // Public Play can wake a mixer immediately, but its routed voice is submitted by
        // the audio update. Burst renders without updates do not submit a new voice.
        if !self.defer_stream_completion_callbacks {
            self.completed_stream_tokens.clear();
        }
        for (&handle, source) in &mut self.sources {
            // Component completion is published on the audio update. A decoded
            // main keeps its final position until that update, while retirement
            // of the real voice and completed one-shots follows the DSP frontier.
            for shot in &mut source.completed_shots {
                if !shot.stream_released && (shot.rejected || self.frames >= shot.end) {
                    shot.stream_released = true;
                    source.state_may_have_changed = true;
                    if shot.stream_token != 0 {
                        self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                        self.completed_stream_tokens
                            .push((handle, shot.stream_token));
                    }
                }
            }
            let shots_before = source.completed_shots.len();
            source
                .completed_shots
                .retain(|shot| !shot.rejected && self.frames <= shot.end);
            if source.completed_shots.len() != shots_before {
                source.state_may_have_changed = true;
            }
            if let Some(main) = &mut source.completed_main {
                if main.rejected {
                    if !main.stream_released && main.stream_token != 0 {
                        self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                        self.completed_stream_tokens
                            .push((handle, main.stream_token));
                    }
                    source.completed_main = None;
                    source.state_may_have_changed = true;
                } else {
                    if self.frames >= main.end {
                        if !main.stream_released {
                            main.stream_released = true;
                            source.pending_position = if self.output_rules.stream_completion {
                                source.saved_seek_position
                            } else {
                                0.0
                            };
                            source.state_may_have_changed = true;
                            if main.stream_token != 0 {
                                self.tracked_stream_tokens =
                                    self.tracked_stream_tokens.saturating_sub(1);
                                self.completed_stream_tokens
                                    .push((handle, main.stream_token));
                            }
                        } else if !self.output_rules.stream_completion {
                            if source.pending_position.to_bits() != 0.0f64.to_bits() {
                                source.pending_position = 0.0;
                                source.state_may_have_changed = true;
                            }
                        }
                    }
                    if self.frames > main.end {
                        source.completed_main = None;
                        source.state_may_have_changed = true;
                    }
                }
            }
            if let Some(voice) = &mut source.main {
                voice.submitted = true;
                voice.start_pending = false;
            }
            for voice in &mut source.one_shots {
                voice.submitted = true;
            }
        }
        if !self.defer_stream_completion_callbacks
            && let Some(cb) = self.callback
        {
            for &(handle, token) in &self.completed_stream_tokens {
                invoke_callback(
                    cb,
                    callback::STREAM_VOICE_COMPLETED,
                    handle,
                    std::ptr::null_mut(),
                    0,
                    0,
                    token as i64,
                );
            }
        }
        if !self.root_mixers.is_empty() {
            self.refresh_active_mixer_roots();
            for &root_handle in &self.root_mixers {
                let Some(node) = self.group_nodes.get_mut(&root_handle) else {
                    continue;
                };
                if self.active_roots.contains(&root_handle) || !node.spec.enable_suspend {
                    node.suspended = false;
                    node.last_active = self.frames;
                } else if self.frames.saturating_sub(node.last_active)
                    > self.config.sample_rate as u64
                {
                    node.suspended = true;
                }
            }
        }
    }

    pub(super) fn refresh_active_mixer_roots(&mut self) {
        self.active_roots.clear();
        if self.root_mixers.is_empty() {
            return;
        }
        // A playing clipless callback is activity even when it generates silence.
        for source in self.sources.values().filter(|s| s.active()) {
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(group) = self.group_nodes.get(&handle) else {
                    break;
                };
                // A muted route contributes no activity to its mixer, even while its source
                // remains playing and real. A silent clip on an unmuted route does. The
                // independent lifecycle probe makes this distinction audible with a sibling Echo.
                if group.spec.muted {
                    break;
                }
                if handle == group.spec.mixer && !self.active_roots.insert(handle) {
                    break;
                }
                handle = group.spec.parent;
            }
        }
    }

    /// SFX Reverb in a layout wider than stereo runs one instance per channel pair
    /// (unmeasured). Says so once.
    pub(super) fn warn_surround_reverb(&mut self) {
        if self.config.extra_pairs() > 0
            && !self.warned_surround_reverb
            && self.group_nodes.values().any(|node| {
                node.effects.iter().any(|e| {
                    e.kind() == Some(EffectKind::SfxReverb) && !e.spec.surround_effects_measured
                })
            })
        {
            self.warned_surround_reverb = true;
            tracing::warn!(
                "audio: SFX Reverb in surround output reverberates each channel pair on its own \
                 (unmeasured)"
            );
        }
    }

    pub(super) fn activate_and_wake_mixers(&mut self) {
        if self.root_mixers.is_empty() {
            return;
        }
        let all_activated_and_awake = self.root_mixers.iter().all(|root| {
            self.activated_mixers.contains(root)
                && self
                    .group_nodes
                    .get(root)
                    .is_some_and(|node| !node.suspended)
        });
        if all_activated_and_awake {
            return;
        }
        // A graph first participates when a routed source starts, including a pending
        // voice. Merely loading it or registering a sink does not process its DSP.
        for source in self.sources.values().filter(|s| s.active()) {
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(node) = self.group_nodes.get(&handle) else {
                    break;
                };
                if handle == node.spec.mixer {
                    self.activated_mixers.insert(handle);
                }
                handle = node.spec.parent;
            }
        }
        // New voices wake immediately, even when no main-thread update intervenes. Waking
        // preserves effect history and the input fade; parameter submissions alone do not wake.
        self.refresh_active_mixer_roots();
        for root in &self.active_roots {
            if let Some(node) = self.group_nodes.get_mut(root)
                && node.suspended
            {
                node.suspended = false;
                node.last_active = self.frames;
            }
        }
    }

    pub(super) fn render_groups_range(
        &mut self,
        n: usize,
        t0: u64,
        into_dsp: bool,
        dst_stride: usize,
    ) {
        let config = self.config;
        let callback = self.callback;
        for &handle in &self.group_order {
            let root = self.group_nodes[&handle].spec.mixer;
            if self
                .group_nodes
                .get(&root)
                .is_some_and(|node| node.suspended)
                || (root != 0 && !self.activated_mixers.contains(&root))
            {
                // A suspended graph does not write registered group sinks. The caller retains
                // its previous block, while the device stream and listener receive silence.
                continue;
            }
            // Frames since the mixer started: its root renders last, so its count is still the
            // block's start. Sidechains stay silent through the mixer's first DSP block, also for
            // groups registered later (tests/projects/mixerduck late source cases).
            let mixer_start = self
                .group_nodes
                .get(&root)
                .map_or(self.group_nodes[&handle].rendered, |r| r.rendered);
            let muted = (config.buffer_size as usize).saturating_sub(mixer_start);
            let node = self.group_nodes.get_mut(&handle).unwrap();
            // The chain's kind/placement/bypass rule is cached when it is configured.
            if node.input_fade {
                let fade_start = if node.spec.input_fade_from_mixer {
                    mixer_start
                } else {
                    node.rendered
                };
                let lanes = node.lanes.iter_mut().map(|lane| &mut lane.buffer);
                for buffer in std::iter::once(&mut node.buffer).chain(lanes) {
                    for (frame, stereo) in buffer[..n * 2].chunks_exact_mut(2).enumerate() {
                        let age = fade_start + frame;
                        let gain = if node.spec.input_fade_from_mixer {
                            self.input_fade_curve.get(age).copied().unwrap_or(1.0)
                        } else {
                            (age as f32 / config.buffer_size.max(1) as f32).min(1.0)
                        };
                        for sample in stereo {
                            *sample *= gain;
                        }
                    }
                }
            }
            node.rendered += n;
            node.process_effects(
                n,
                &mut self.sidechains,
                &mut self.sidechain_lanes,
                muted,
                self.listener_matrix,
            );
            if node.spec.muted {
                node.buffer[..n * 2].fill(0.0);
                for lane in &mut node.lanes {
                    lane.buffer[..n * 2].fill(0.0);
                }
            }
            if self.meter_enabled.load(Ordering::Relaxed) {
                let mut pk_l = 0.0_f32;
                let mut pk_r = 0.0_f32;
                for frame in node.buffer[..n * 2].chunks_exact(2) {
                    pk_l = pk_l.max(frame[0].abs());
                    pk_r = pk_r.max(frame[1].abs());
                }
                node.peak_left = pk_l.max(node.peak_left * 0.88);
                node.peak_right = pk_r.max(node.peak_right * 0.88);
            }
            if root == handle {
                let window = config.buffer_size.max(1) as u64;
                let mut start = 0;
                while start < n {
                    let frame = t0 + start as u64;
                    let count = (n - start).min((window - frame % window) as usize);
                    for &sample in &node.buffer[start * 2..(start + count) * 2] {
                        node.energy += sample as f64 * sample as f64;
                    }
                    // Every channel of the layout counts (unmeasured beyond stereo).
                    for lane in &node.lanes {
                        for &sample in &lane.buffer[start * 2..(start + count) * 2] {
                            node.energy += sample as f64 * sample as f64;
                        }
                    }
                    let end = frame + count as u64;
                    if end % window == 0 {
                        // The front pair's two lanes, else every layout channel.
                        let channels = if node.lanes.is_empty() {
                            2
                        } else {
                            config.output_channels() as u64
                        };
                        if node.energy / (window * channels) as f64
                            >= (node.spec.suspend_threshold as f64).powi(2)
                        {
                            node.last_active = end - window;
                        }
                        node.energy = 0.0;
                    }
                    start += count;
                }
            }
            if node.spec.observe
                && let Some(cb) = callback
            {
                invoke_callback(
                    cb,
                    callback::GROUP_OUTPUT,
                    handle,
                    node.buffer.as_mut_ptr(),
                    n as i32,
                    2,
                    0,
                );
            }
            let parent = node.spec.parent;
            if let Some(sink) = self.capture_sinks.get_mut(&handle) {
                // The sink holds the output layout's channels, as the device stream does.
                let channels = config.output_channels();
                let mono = config.speaker_mode == speaker_mode::MONO;
                for frame in 0..n {
                    let (l, r) = (node.buffer[frame * 2], node.buffer[frame * 2 + 1]);
                    if channels == 1 || mono {
                        sink.samples.push((l + r) * 0.5);
                        continue;
                    }
                    sink.samples.extend_from_slice(&[l, r]);
                    for channel in 0..channels - 2 {
                        sink.samples.push(
                            node.lanes
                                .get(channel / 2)
                                .map_or(0.0, |lane| lane.buffer[frame * 2 + channel % 2]),
                        );
                    }
                }
                if sink.request.exclude_from_mix {
                    continue;
                }
            }
            // Remove the buffer temporarily to borrow the parent without copying or allocating.
            let buffer = std::mem::take(&mut node.buffer);
            let lanes = std::mem::take(&mut node.lanes);
            let mut parent_node = self.group_nodes.get_mut(&parent);
            let mix_dst = if into_dsp {
                &mut self.dsp_mix
            } else {
                &mut self.mix
            };
            let mix_extra_dst = if into_dsp {
                &mut self.dsp_mix_extra
            } else {
                &mut self.mix_extra
            };
            for (pair, lane) in lanes.iter().enumerate() {
                let to = match parent_node.as_deref_mut() {
                    Some(parent) => &mut parent.lanes[pair].buffer[..n * 2],
                    None => &mut mix_extra_dst[pair * dst_stride..pair * dst_stride + n * 2],
                };
                for (m, b) in to.iter_mut().zip(lane.buffer.iter()) {
                    *m += *b;
                }
            }
            let target =
                parent_node.map_or(&mut mix_dst[..n * 2], |node| &mut node.buffer[..n * 2]);
            for (m, b) in target.iter_mut().zip(buffer.iter()) {
                *m += *b;
            }
            let node = self.group_nodes.get_mut(&handle).unwrap();
            node.buffer = buffer;
            node.lanes = lanes;
        }
    }
}
