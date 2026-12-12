use super::*;
use protocol::{AudioSourceCommand, command, voice_state};

pub(super) mod allocations {
    use std::{
        alloc::{GlobalAlloc, Layout, System},
        cell::Cell,
    };
    thread_local! {
        static COUNT: Cell<Option<u64>> = const { Cell::new(None) };
    }
    struct Allocator;
    #[global_allocator]
    static ALLOCATOR: Allocator = Allocator;
    unsafe impl GlobalAlloc for Allocator {
        unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
            let _ = COUNT.try_with(|count| {
                if let Some(n) = count.get() {
                    count.set(Some(n + 1));
                }
            });
            unsafe { System.alloc(layout) }
        }
        unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
            unsafe { System.dealloc(ptr, layout) }
        }
        unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, size: usize) -> *mut u8 {
            let _ = COUNT.try_with(|count| {
                if let Some(n) = count.get() {
                    count.set(Some(n + 1));
                }
            });
            unsafe { System.realloc(ptr, layout, size) }
        }
    }
    pub fn start() {
        COUNT.with(|count| count.set(Some(0)));
    }
    pub fn finish() -> u64 {
        COUNT.with(|count| count.replace(None).unwrap())
    }
}

#[test]
fn first_and_repeated_reset_renders_allocate_nothing_with_routing_and_filters() {
    static FILTERS: AtomicU32 = AtomicU32::new(0);
    static GROUPS: AtomicU32 = AtomicU32::new(0);
    extern "C" fn callback(kind: i32, _: u64, data: *mut f32, _: i32, _: i32, _: i64) {
        if kind == protocol::callback::PREPARE_RENDER_BUFFER {
            // SAFETY: preparation lends one writable success value on the caller.
            unsafe {
                *data = 1.0;
            }
        }
        if kind == protocol::callback::SOURCE_FILTER {
            FILTERS.fetch_add(1, Ordering::Relaxed);
        }
        if kind == protocol::callback::GROUP_OUTPUT {
            GROUPS.fetch_add(1, Ordering::Relaxed);
        }
    }
    // Mono and 5.1 also lend the scripts layout-sized buffers (on an eight-channel device).
    for speaker_mode in [
        mixer::speaker_mode::STEREO,
        mixer::speaker_mode::MONO,
        mixer::speaker_mode::MODE_5POINT1,
    ] {
        let engine = Engine::with_virtual_channels(
            ProjectAudioSettings {
                dsp_buffer_size: 2048,
                speaker_mode,
                ..Default::default()
            },
            false,
            mixer::MAX_OUTPUT_CHANNELS,
        );
        assert_eq!(engine.mixer().config.speaker_mode, speaker_mode);
        for iteration in 0..3 {
            let before_filters = FILTERS.load(Ordering::Relaxed);
            let before_groups = GROUPS.load(Ordering::Relaxed);
            {
                let mut mixer = engine.mixer();
                mixer.set_callback(Some(callback));
                mixer.listener_filter = true;
                mixer.configure_group(serde_json::from_value(serde_json::json!({
                "handle": 4, "mixer": 4, "parent": 0, "muted": false, "bypass": false, "observe": true, "effects": []
            })).unwrap()).unwrap();
                mixer.add_clip(1, Clip::new(1, 48000, vec![0.125; 48000]));
                mixer.update_source(
                    9,
                    SourceParams {
                        clip: 1,
                        group: 4,
                        flags: protocol::source_flags::FILTER | protocol::source_flags::LOOP,
                        ..Default::default()
                    },
                );
                mixer.command(
                    9,
                    &AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                );
                mixer.add_clip(
                    2,
                    Clip {
                        channels: 1,
                        rate: 48000,
                        frames: 5000,
                        stream: true,
                        ..Default::default()
                    },
                );
                mixer.update_source(
                    10,
                    SourceParams {
                        clip: 2,
                        group: 4,
                        pitch: -3.0,
                        flags: protocol::source_flags::LOOP,
                        ..Default::default()
                    },
                );
                mixer.command(
                    10,
                    &AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                );
                mixer.update_source(
                    11,
                    SourceParams {
                        group: 4,
                        flags: protocol::source_flags::FILTER,
                        ..Default::default()
                    },
                );
                mixer.command(
                    11,
                    &AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                );
                mixer.update_suspension();
                if iteration == 2 {
                    mixer.add_clip(3, Clip::new(1, 48000, vec![0.25]));
                    for _ in 0..4 {
                        mixer.command(
                            9,
                            &AudioSourceCommand {
                                kind: command::PLAY_ONE_SHOT,
                                clip: 3,
                                volume_scale: 1.0,
                                ..Default::default()
                            },
                        );
                    }
                    mixer.update_suspension();
                    mixer.render(&mut [0.0; 512], 2);
                    mixer.command(
                        9,
                        &AudioSourceCommand {
                            kind: command::PLAY_ONE_SHOT,
                            clip: 3,
                            volume_scale: 1.0,
                            ..Default::default()
                        },
                    );
                    mixer.update_suspension();
                }
            }
            assert!(engine.capture_start());
            assert!(engine.reset_with_capture_tail(engine.configuration(), true));
            assert!(FILTERS.load(Ordering::Relaxed) > before_filters);
            assert!(GROUPS.load(Ordering::Relaxed) > before_groups);
            let worker = engine.reset_worker.lock().unwrap();
            assert_eq!(
                worker.as_ref().unwrap().allocations.load(Ordering::Relaxed),
                0,
                "speaker mode {speaker_mode}"
            );
        }
    }
}

#[test]
fn managed_preparation_failure_preserves_capture_clock_and_playback() {
    static ALLOW: AtomicBool = AtomicBool::new(false);
    static DELIVERED: AtomicU32 = AtomicU32::new(0);
    extern "C" fn callback(kind: i32, _: u64, data: *mut f32, _: i32, _: i32, _: i64) {
        if kind == protocol::callback::PREPARE_RENDER_BUFFER && ALLOW.load(Ordering::Relaxed) {
            // SAFETY: preparation lends one writable success value on the caller.
            unsafe {
                *data = 1.0;
            }
        }
        if kind == protocol::callback::LISTENER_FILTER {
            DELIVERED.fetch_add(1, Ordering::Relaxed);
        }
    }
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    {
        let mut mixer = engine.mixer();
        mixer.set_callback(Some(callback));
        mixer.listener_filter = true;
        mixer.add_clip(1, Clip::new(1, 48000, vec![0.125; 48000]));
        mixer.update_source(
            9,
            SourceParams {
                clip: 1,
                ..Default::default()
            },
        );
        mixer.command(
            9,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        mixer.update_suspension();
    }
    let before = engine.configuration();
    let requested = AudioConfiguration {
        sample_rate: 44100,
        ..before
    };
    assert!(engine.capture_start());
    assert!(!engine.reset_with_capture_tail(requested, true));
    assert_eq!(engine.configuration(), before);
    assert_eq!(engine.dsp_time(), 0.0);
    assert!(engine.capturing.load(Ordering::Acquire));
    assert_eq!(engine.mixer().source_state(9).main, voice_state::PLAYING);
    assert_eq!(DELIVERED.load(Ordering::Relaxed), 0);
    ALLOW.store(true, Ordering::Relaxed);
    assert!(engine.reset_with_capture_tail(requested, true));
    assert_eq!(engine.configuration(), requested);
    assert!(!engine.capturing.load(Ordering::Acquire));
    assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
    assert_eq!(DELIVERED.load(Ordering::Relaxed), 1);
}

#[test]
fn capture_start_waits_for_the_in_flight_mixer_and_clock_update() {
    use std::{sync::mpsc, time::Duration};

    let engine = Arc::new(Engine::new(ProjectAudioSettings::default(), false));
    let mut mixer = engine.mixer();
    let (entered_tx, entered_rx) = mpsc::channel();
    let (started_tx, started_rx) = mpsc::channel();
    let capture = engine.clone();
    let thread = std::thread::spawn(move || {
        entered_tx.send(()).unwrap();
        let started = capture.capture_start();
        started_tx.send((started, capture.dsp_time())).unwrap();
    });
    entered_rx.recv_timeout(Duration::from_secs(5)).unwrap();
    let early = started_rx.recv_timeout(Duration::from_millis(100));
    let flag_during_device_block = engine.capturing.load(Ordering::Acquire);
    mixer.render(&mut vec![0.0; 2048], 2);
    engine.clock.store(&mixer);
    let completed_device_time = engine.dsp_time();
    drop(mixer);
    let started = match early {
        Ok(value) => value,
        Err(_) => started_rx.recv_timeout(Duration::from_secs(5)).unwrap(),
    };
    thread.join().unwrap();
    assert!(
        early.is_err(),
        "capture returned while the device still owned the mixer"
    );
    assert!(!flag_during_device_block);
    assert!(started.0);
    assert!(completed_device_time > 0.0);
    assert_eq!(started.1, completed_device_time);
}

#[test]
fn offline_capture_preserves_native_partial_buffers_and_pending_sample_counts() {
    let reference = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/renderer-api");
    let header: serde_json::Value =
        serde_json::from_slice(&std::fs::read(reference.join("capture.json")).unwrap()).unwrap();
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 48000,
            ..Default::default()
        },
        false,
    );
    assert!(!engine.capture_stop());
    assert!(engine.capture_start());
    assert!(!engine.capture_start());
    // The measured property round trip truncates the requested duration at the existing
    // rational-time tick rate. Keep the exact float passed to AudioRenderer after that view.
    let ticks = ((1024.0f32 / 48000.0) as f64 * 141120000.0) as i64;
    let duration = (ticks as f64 / 141120000.0) as f32;
    let restored_ticks = (duration as f64 * 141120000.0) as i64;
    let duration = (restored_ticks as f64 / 141120000.0) as f32;
    assert_eq!(
        engine.capture_sample_count(duration),
        header["count.started"].as_u64().unwrap() as u32
    );
    for length in [0, 1, 2, 2046, 2047, 2048, 2049, 2050, 4096] {
        let mut actual = vec![123.0; length];
        let output = engine.capture_render(length, Vec::new(), duration).unwrap();
        assert!(output.ok);
        actual[..output.samples.len()].copy_from_slice(&output.samples);
        let expected = std::fs::read(reference.join(format!("render_{length}.f32"))).unwrap();
        let failures: Vec<_> = expected
            .chunks_exact(4)
            .zip(actual)
            .enumerate()
            .filter_map(|(i, (bytes, value))| {
                let native = f32::from_le_bytes(bytes.try_into().unwrap());
                (value != native).then_some((i, native, value))
            })
            .collect();
        assert!(
            failures.is_empty(),
            "length {length}, every failing (sample, Native, engine): {failures:?}"
        );
        assert_eq!(
            engine.capture_sample_count(duration),
            header[format!("count.{length}")].as_u64().unwrap() as u32
        );
    }
    assert!(engine.capture_stop());
    assert!(!engine.capture_stop());
}

#[test]
fn requests_above_the_driver_capabilities_run_at_them() {
    use mixer::speaker_mode::*;
    let modes = [
        MONO,
        STEREO,
        QUAD,
        SURROUND,
        MODE_5POINT1,
        MODE_7POINT1,
        PROLOGIC,
    ];
    // Device channels -> (capabilities, active layout per requested mode), as recorded.
    for (device, capabilities, active) in [
        (1, STEREO, [1, 2, 2, 2, 2, 2, 7]),
        (2, STEREO, [1, 2, 2, 2, 2, 2, 7]),
        (3, STEREO, [1, 2, 2, 2, 2, 2, 7]),
        (4, QUAD, [1, 2, 3, 3, 3, 3, 7]),
        (5, STEREO, [1, 2, 2, 2, 2, 2, 7]),
        (6, MODE_5POINT1, [1, 2, 3, 4, 5, 5, 7]),
        (7, STEREO, [1, 2, 2, 2, 2, 2, 7]),
        (8, MODE_7POINT1, [1, 2, 3, 4, 5, 6, 7]),
    ] {
        assert_eq!(driver_capabilities(device), capabilities);
        for (requested, active) in modes.into_iter().zip(active) {
            assert_eq!(
                active_speaker_mode(requested, device),
                active,
                "{device} {requested}"
            );
        }
    }
}

#[test]
fn reads_the_audio_manager() {
    let text = "AudioManager:\n  m_Volume: 0.5\n  Rolloff Scale: 2\n  Doppler Factor: 0\n  Default Speaker Mode: 1\n  m_SampleRate: 44100\n  m_DSPBufferSize: 1024\n  m_VirtualVoiceCount: 64\n  m_RealVoiceCount: 8\n  m_DisableAudio: 1\n  m_RequestedDSPBufferSize: 256\n";
    let value = unbound_yaml::parse_value(text).unwrap();
    let s = ProjectAudioSettings::from_value(value.get("AudioManager").unwrap());
    assert_eq!(s.volume, 0.5);
    assert_eq!(s.rolloff_scale, 2.0);
    assert_eq!(s.doppler_factor, 0.0);
    assert_eq!(s.speaker_mode, 1);
    assert_eq!(s.sample_rate, 44100);
    assert_eq!(s.dsp_buffer_size, 256);
    assert_eq!((s.virtual_voices, s.real_voices), (64, 8));
    assert!(s.disable_audio);
}

#[test]
fn the_virtual_device_advances_in_whole_buffers() {
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 1000,
            dsp_buffer_size: 100,
            ..ProjectAudioSettings::default()
        },
        false,
    );
    let packet = AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    };
    // Each frame's real time as it starts, in whole buffers, owing the rest to the next one.
    engine.advance(0.15);
    assert_eq!(engine.dsp_time(), 0.1);
    engine.advance(0.06);
    assert_eq!(engine.dsp_time(), 0.2);
    // The frame's audio update adds nothing, whatever its packet says.
    assert_eq!(
        engine
            .frame(&AudioFramePacket {
                delta_time: 5.0,
                ..packet
            })
            .dsp_time,
        0.2
    );
    engine.advance(0.25);
    assert_eq!(engine.dsp_time(), 0.4);
    engine.advance(0.06);
    assert_eq!(engine.dsp_time(), 0.5);
    engine.advance(-1.0);
    assert_eq!(engine.dsp_time(), 0.5);

    // A clip ends on the virtual clock.
    {
        let mut mixer = engine.mixer();
        mixer.add_clip(1, Clip::new(1, 1000, vec![0.0; 250]));
        mixer.update_source(
            9,
            SourceParams {
                clip: 1,
                ..SourceParams::default()
            },
        );
        mixer.command(
            9,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
    }
    // Frames as the player loop runs them: the audio update of the frame that played it, then
    // the clock as each next frame starts and its audio update at its end.
    engine.frame(&packet);
    engine.advance(0.2);
    engine.frame(&packet);
    assert_eq!(engine.mixer().source_state(9).main, voice_state::PLAYING);
    engine.advance(0.1);
    engine.frame(&packet);
    assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
}

#[test]
fn measured_buffer_requests_survive_startup_and_reset() {
    let settings = ProjectAudioSettings {
        dsp_buffer_size: 32,
        ..Default::default()
    };
    let legacy = Engine::new(settings.clone(), false);
    assert_eq!(legacy.configuration().dsp_buffer_size, 64);
    let measured = Engine::new_with_output_rules(
        settings,
        false,
        unbound_compat::AudioOutputRules::for_version(unbound_compat::UnityVersion::new(
            6000, 0, 71,
        )),
    );
    assert_eq!(measured.configuration().dsp_buffer_size, 32);
    for size in [340, 8192, 32, 97] {
        let mut config = measured.configuration();
        config.dsp_buffer_size = size;
        assert!(measured.reset(config));
        assert_eq!(measured.configuration().dsp_buffer_size, size);
    }
}

#[test]
fn reset_keeps_the_clock_and_stops_voices() {
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 1000,
            dsp_buffer_size: 100,
            ..ProjectAudioSettings::default()
        },
        false,
    );
    engine.advance(1.0);
    let mut configuration = engine.configuration();
    assert_eq!(configuration.sample_rate, 1000);
    assert!(engine.capture_start());
    configuration.sample_rate = 2000;
    assert!(engine.reset(configuration));
    assert!(!engine.capturing.load(Ordering::Acquire));
    assert_eq!(engine.configuration().sample_rate, 2000);
    assert_eq!(engine.dsp_time(), 1.0);
}

#[test]
fn reset_finishes_the_captured_old_buffer_before_reconfiguring() {
    static CALLER: Mutex<Option<std::thread::ThreadId>> = Mutex::new(None);
    static SAME_THREAD: AtomicBool = AtomicBool::new(true);
    *CALLER.lock().unwrap() = Some(std::thread::current().id());
    static FRAMES: AtomicU32 = AtomicU32::new(0);
    static SAMPLE: AtomicU32 = AtomicU32::new(0);
    extern "C" fn callback(kind: i32, _: u64, data: *mut f32, frames: i32, _: i32, _: i64) {
        if kind == protocol::callback::PREPARE_RENDER_BUFFER {
            // SAFETY: preparation lends one writable success value on the caller.
            unsafe {
                *data = 1.0;
            }
        }
        if kind == protocol::callback::LISTENER_FILTER {
            SAME_THREAD.store(
                *CALLER.lock().unwrap() == Some(std::thread::current().id()),
                Ordering::Relaxed,
            );
            FRAMES.fetch_add(frames as u32, Ordering::Relaxed);
            // SAFETY: the mixer lends the complete output buffer for this callback.
            SAMPLE.store(
                unsafe { *data.add((frames as usize - 1) * 2) }.to_bits(),
                Ordering::Relaxed,
            );
        }
    }
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 1000,
            dsp_buffer_size: 100,
            ..Default::default()
        },
        false,
    );
    {
        let mut mixer = engine.mixer();
        mixer.listener_filter = true;
        mixer.set_callback(Some(callback));
        mixer.add_clip(1, Clip::new(2, 1000, vec![0.125; 2000]));
        mixer.update_source(
            9,
            SourceParams {
                clip: 1,
                ..Default::default()
            },
        );
        mixer.command(
            9,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        mixer.update_suspension();
    }
    FRAMES.store(0, Ordering::Relaxed);
    SAMPLE.store(0, Ordering::Relaxed);
    assert!(engine.capture_start());
    let configuration = AudioConfiguration {
        sample_rate: 2000,
        ..engine.configuration()
    };
    assert!(engine.reset_with_capture_tail(configuration, true));
    assert!(!SAME_THREAD.load(Ordering::Relaxed));
    assert_eq!(FRAMES.load(Ordering::Relaxed), 100);
    assert_eq!(f32::from_bits(SAMPLE.load(Ordering::Relaxed)), 0.125);
    assert_eq!(engine.dsp_time(), 0.1);
    assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
    assert!(!engine.capturing.load(Ordering::Acquire));
    // An ordinary reset has no captured output to finish.
    assert!(engine.reset_with_capture_tail(configuration, true));
    assert_eq!(FRAMES.load(Ordering::Relaxed), 100);
    assert_eq!(engine.dsp_time(), 0.1);
}

#[test]
fn reset_rejects_oversized_chorus_before_changing_the_configuration() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    engine
        .mixer()
        .configure_group(
            serde_json::from_value(serde_json::json!({
                "handle": 1, "parent": 0, "muted": false, "bypass": false,
                "effects": [{ "id": "chorus", "kind": "Chorus", "chorus": {
                    "dry": 0.5, "wet1": 0.5, "wet2": 0.5, "wet3": 0.5,
                    "delay": 40.0, "rate": 0.8, "depth": 0.03 } }]
            }))
            .unwrap(),
        )
        .unwrap();
    let before = engine.configuration();
    assert!(engine.capture_start());
    assert!(!engine.reset(AudioConfiguration {
        sample_rate: i32::MAX as u32,
        ..before
    }));
    assert_eq!(engine.configuration(), before);
    assert!(engine.capturing.load(Ordering::Acquire));
}

#[test]
fn rejected_reset_buffer_preserves_capture_and_does_not_process_the_old_output() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    engine
        .mixer()
        .configure_group(
            serde_json::from_value(serde_json::json!({
                "handle": 1, "parent": 0, "muted": false, "bypass": false,
                "effects": [{ "id": "chorus", "kind": "Chorus", "chorus": {
                    "dry": 0.5, "wet1": 0.5, "wet2": 0.5, "wet3": 0.5,
                    "delay": 40.0, "rate": 0.8, "depth": 0.03 } }]
            }))
            .unwrap(),
        )
        .unwrap();
    let before = engine.configuration();
    assert!(engine.capture_start());
    assert!(!engine.reset_with_capture_tail(
        AudioConfiguration {
            dsp_buffer_size: u32::MAX,
            ..before
        },
        true
    ));
    assert_eq!(engine.configuration(), before);
    assert_eq!(engine.dsp_time(), 0.0);
    assert!(engine.capturing.load(Ordering::Acquire));
}

#[test]
fn oversized_closing_buffer_fails_without_allocating_or_changing_capture() {
    let engine = Engine::new(
        ProjectAudioSettings {
            dsp_buffer_size: u32::MAX,
            ..Default::default()
        },
        false,
    );
    assert!(engine.capture_start());
    let before = engine.configuration();
    let valid = AudioConfiguration {
        dsp_buffer_size: 1024,
        ..before
    };
    assert!(!engine.reset_with_capture_tail(valid, true));
    assert_eq!(engine.configuration(), before);
    assert_eq!(engine.dsp_time(), 0.0);
    assert!(engine.capturing.load(Ordering::Acquire));
    assert!(engine.capture_stop());
    assert!(engine.reset_with_capture_tail(valid, true));
    assert_eq!(engine.configuration().dsp_buffer_size, 1024);
}

#[test]
fn reset_rejects_oversized_echo_before_changing_the_configuration() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    for delay in [500.0, 5000.0] {
        let spec = serde_json::from_value(serde_json::json!({
            "handle": 1, "parent": 0, "muted": false, "bypass": false,
            "effects": [{ "id": "echo", "kind": "Echo", "delay": delay }]
        }))
        .unwrap();
        engine.mixer().configure_group(spec).unwrap();
        let before = engine.configuration();
        if !engine.capturing.load(Ordering::Acquire) {
            assert!(engine.capture_start());
        }
        assert!(!engine.reset(AudioConfiguration {
            sample_rate: i32::MAX as u32,
            ..before
        }));
        assert_eq!(engine.configuration(), before);
        assert!(engine.capturing.load(Ordering::Acquire));
    }
    assert!(engine.reset(AudioConfiguration {
        sample_rate: 44100,
        ..engine.configuration()
    }));
    assert_eq!(engine.configuration().sample_rate, 44100);
}

// ------------------------------------------------------------------ RT lock-free & re-entrancy tests

static REENTRANT_TEST_LOCK: Mutex<()> = Mutex::new(());
static REENTRANT_ENGINE: RwLock<Option<Arc<Engine>>> = RwLock::new(None);
static REENTRANT_FILTER_CALLS: AtomicU32 = AtomicU32::new(0);
static REENTRANT_PCM_CALLS: AtomicU32 = AtomicU32::new(0);
static REENTRANT_SAW_PLAYING: AtomicBool = AtomicBool::new(false);
static REENTRANT_RELEASE_ON_CALL: AtomicBool = AtomicBool::new(false);
static REENTRANT_SLEEP_MS: AtomicU64 = AtomicU64::new(0);

extern "C" fn reentrant_test_callback(
    kind: i32,
    handle: u64,
    data: *mut f32,
    frames: i32,
    channels: i32,
    _arg: i64,
) {
    let sleep_ms = REENTRANT_SLEEP_MS.load(Ordering::Acquire);
    if sleep_ms > 0 && kind == callback::SOURCE_FILTER {
        std::thread::sleep(std::time::Duration::from_millis(sleep_ms));
    }
    let engine = REENTRANT_ENGINE
        .read()
        .unwrap()
        .as_ref()
        .cloned()
        .expect("test engine installed");
    match kind {
        callback::SOURCE_FILTER => {
            let call = REENTRANT_FILTER_CALLS.fetch_add(1, Ordering::Relaxed);
            let _dsp = engine.dsp_time();
            let state = engine.source_state(handle);
            if state.main == voice_state::PLAYING {
                REENTRANT_SAW_PLAYING.store(true, Ordering::Release);
            }
            // Re-entrantly mutate volume, pitch, group gain, clip data, and seek.
            let new_vol = if call % 2 == 0 { 0.5 } else { 0.25 };
            let _ = engine.update_source(
                handle,
                SourceParams {
                    clip: 1,
                    group: 5,
                    volume: new_vol,
                    pitch: 1.25,
                    flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            );
            engine.update_group(5, 0.75, 1.0);
            let mut clip_sample = [0.0f32; 2];
            let _ = engine.clip_data(1, 0, &mut clip_sample, false);
            clip_sample[0] = 0.25;
            let _ = engine.clip_data(1, 0, &mut clip_sample, true);
            let mut out_probe = [0.0f32; 8];
            let _ = engine.output_data(handle, 0, &mut out_probe, -1);
            let _ = engine.output_data(0, 0, &mut out_probe, -1);
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 1.0,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
            if REENTRANT_RELEASE_ON_CALL.load(Ordering::Acquire) {
                engine.release_source(handle);
                engine.release_clip(1);
            }
            if !data.is_null() && frames > 0 && channels > 0 {
                let slice =
                    unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
                for sample in slice {
                    *sample += 0.125;
                }
            }
        }
        callback::PCM_READ => {
            REENTRANT_PCM_CALLS.fetch_add(1, Ordering::Relaxed);
            let _dsp = engine.dsp_time();
            let st = engine.source_state(10);
            if st.main == voice_state::PLAYING {
                REENTRANT_SAW_PLAYING.store(true, Ordering::Release);
            }
            let _ = engine.update_source(
                10,
                SourceParams {
                    clip: handle,
                    group: 5,
                    volume: 0.8,
                    pitch: 1.0,
                    flags: source_flags::LOOP,
                    ..Default::default()
                },
            );
            let _ = engine.source_command(
                10,
                AudioSourceCommand {
                    kind: command::SEEK,
                    time: 16.0,
                    ..Default::default()
                },
            );
            engine.update_group(5, 0.9, 1.0);
            if REENTRANT_RELEASE_ON_CALL.load(Ordering::Acquire) {
                engine.release_source(10);
                engine.release_clip(handle);
            }
            if !data.is_null() && frames > 0 && channels > 0 {
                let slice =
                    unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
                slice.fill(0.2);
            }
        }
        _ => {}
    }
}

#[test]
fn reentrant_source_filter_and_pcm_reader_callbacks_never_deadlock_realtime_or_virtual() {
    let _serial = REENTRANT_TEST_LOCK
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    for realtime_mode in [false, true] {
        REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
        REENTRANT_PCM_CALLS.store(0, Ordering::Release);
        REENTRANT_SAW_PLAYING.store(false, Ordering::Release);
        REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
        REENTRANT_SLEEP_MS.store(0, Ordering::Release);

        let engine = Arc::new(Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        ));
        if realtime_mode {
            engine.has_device_flag.store(true, Ordering::Release);
            engine.mixer().discard_output = false;
        }
        *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
        engine.set_callback(Some(reentrant_test_callback));
        engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
        engine.add_clip(
            2,
            Clip {
                channels: 1,
                rate: 48000,
                frames: 8192,
                stream: true,
                ..Default::default()
            },
        );
        assert_eq!(
            engine.update_source(
                9,
                SourceParams {
                    clip: 1,
                    group: 5,
                    volume: 1.0,
                    pitch: 1.0,
                    flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            ),
            0
        );
        assert_eq!(
            engine.update_source(
                10,
                SourceParams {
                    clip: 2,
                    group: 5,
                    volume: 1.0,
                    pitch: 1.0,
                    flags: source_flags::LOOP,
                    ..Default::default()
                },
            ),
            0
        );
        assert_eq!(
            engine.source_command(
                9,
                AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            ),
            1
        );
        assert_eq!(
            engine.source_command(
                10,
                AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            ),
            1
        );
        // Submit voices via frame update.
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });
        assert_eq!(engine.source_state(9).main, voice_state::PLAYING);
        assert_eq!(engine.source_state(10).main, voice_state::PLAYING);

        if realtime_mode {
            let mut render = engine.build_render_fn();
            let handle = std::thread::spawn(move || {
                let mut out = vec![0.0f32; 512 * 2];
                for _ in 0..4 {
                    render(&mut out, 2);
                }
                out
            });
            let out = handle.join().expect("RT render thread must not deadlock");
            assert!(out.iter().any(|&s| s.abs() > 0.01));
        } else {
            engine.advance(0.05);
        }

        assert!(REENTRANT_FILTER_CALLS.load(Ordering::Acquire) > 0);
        assert!(REENTRANT_PCM_CALLS.load(Ordering::Acquire) > 0);
        assert!(REENTRANT_SAW_PLAYING.load(Ordering::Acquire));
        assert!(engine.dsp_time() > 0.0);

        *REENTRANT_ENGINE.write().unwrap() = None;
    }
}

#[test]
fn callback_releasing_source_and_clip_mid_render_resumes_safely() {
    let _serial = REENTRANT_TEST_LOCK
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
    REENTRANT_PCM_CALLS.store(0, Ordering::Release);
    REENTRANT_RELEASE_ON_CALL.store(true, Ordering::Release);
    REENTRANT_SLEEP_MS.store(0, Ordering::Release);

    let engine = Arc::new(Engine::new(
        ProjectAudioSettings {
            sample_rate: 48000,
            dsp_buffer_size: 256,
            ..Default::default()
        },
        false,
    ));
    engine.has_device_flag.store(true, Ordering::Release);
    engine.mixer().discard_output = false;
    *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
    engine.set_callback(Some(reentrant_test_callback));
    engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
    engine.add_clip(
        2,
        Clip {
            channels: 1,
            rate: 48000,
            frames: 8192,
            stream: true,
            ..Default::default()
        },
    );
    engine.update_source(
        9,
        SourceParams {
            clip: 1,
            flags: source_flags::FILTER | source_flags::LOOP,
            ..Default::default()
        },
    );
    engine.update_source(
        10,
        SourceParams {
            clip: 2,
            flags: source_flags::LOOP,
            ..Default::default()
        },
    );
    engine.source_command(
        9,
        AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        },
    );
    engine.source_command(
        10,
        AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        },
    );
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });

    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 256 * 2];
    // First render triggers callbacks which release both sources and clips mid-render.
    render(&mut out, 2);
    assert!(REENTRANT_FILTER_CALLS.load(Ordering::Acquire) > 0);
    assert!(REENTRANT_PCM_CALLS.load(Ordering::Acquire) > 0);
    // Subsequent render drains the queued releases and produces clean silence with no panic.
    out.fill(99.0);
    render(&mut out, 2);
    assert!(out.iter().all(|&s| s == 0.0));
    assert_eq!(engine.source_state(9).main, voice_state::NONE);
    assert_eq!(engine.source_state(10).main, voice_state::NONE);

    REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
    *REENTRANT_ENGINE.write().unwrap() = None;
}

#[test]
fn concurrent_main_thread_and_rt_audio_thread_stress_and_gc_stall_isolation() {
    let _serial = REENTRANT_TEST_LOCK
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
    REENTRANT_PCM_CALLS.store(0, Ordering::Release);
    REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
    REENTRANT_SLEEP_MS.store(0, Ordering::Release);

    let engine = Arc::new(Engine::new(
        ProjectAudioSettings {
            sample_rate: 48000,
            dsp_buffer_size: 256,
            ..Default::default()
        },
        false,
    ));
    engine.has_device_flag.store(true, Ordering::Release);
    engine.mixer().discard_output = false;
    *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
    engine.set_callback(Some(reentrant_test_callback));
    engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
    engine.add_clip(
        2,
        Clip {
            channels: 1,
            rate: 48000,
            frames: 8192,
            stream: true,
            ..Default::default()
        },
    );
    engine.update_source(
        9,
        SourceParams {
            clip: 1,
            group: 5,
            flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
            ..Default::default()
        },
    );
    engine.update_source(
        10,
        SourceParams {
            clip: 2,
            group: 5,
            flags: source_flags::LOOP,
            ..Default::default()
        },
    );
    engine.source_command(
        9,
        AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        },
    );
    engine.source_command(
        10,
        AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        },
    );
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });

    let stop = Arc::new(AtomicBool::new(false));
    let rt_stop = stop.clone();
    let mut render = engine.build_render_fn();
    let rt_thread = std::thread::spawn(move || {
        let mut out = vec![0.0f32; 256 * 2];
        let mut blocks = 0u64;
        while !rt_stop.load(Ordering::Acquire) {
            render(&mut out, 2);
            blocks += 1;
        }
        blocks
    });

    // Concurrent main-thread + peer-thread mutations and queries against live RT thread.
    for i in 0..500u32 {
        engine.update_source(
            9,
            SourceParams {
                clip: 1,
                group: 5,
                volume: (i % 10) as f32 * 0.1,
                pitch: 0.5 + (i % 5) as f32 * 0.25,
                flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        );
        engine.update_group(5, 0.5 + (i % 4) as f32 * 0.1, 1.0);
        let _ = engine.source_state(9);
        let _ = engine.source_state(10);
        let mut probe = [0.0f32; 16];
        let _ = engine.output_data(9, 0, &mut probe, -1);
        let _ = engine.clip_data(1, 0, &mut probe[..4], false);
        if i % 25 == 0 {
            let _ = engine.source_command(
                9,
                AudioSourceCommand {
                    kind: command::PAUSE,
                    ..Default::default()
                },
            );
            assert_eq!(engine.source_state(9).main, voice_state::PAUSED);
            let _ = engine.source_command(
                9,
                AudioSourceCommand {
                    kind: command::UNPAUSE,
                    ..Default::default()
                },
            );
            assert_eq!(engine.source_state(9).main, voice_state::PLAYING);
        }
        if i % 50 == 0 {
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 1.0,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
        }
    }

    // Simulate a 40ms CoreCLR GC pause inside OnAudioFilterRead and prove the main thread
    // does not stall on the mixer render mutex.
    REENTRANT_SLEEP_MS.store(40, Ordering::Release);
    let before_calls = REENTRANT_FILTER_CALLS.load(Ordering::Acquire);
    let wait_start = std::time::Instant::now();
    while REENTRANT_FILTER_CALLS.load(Ordering::Acquire) == before_calls
        && wait_start.elapsed() < std::time::Duration::from_secs(2)
    {
        std::thread::yield_now();
    }
    let main_start = std::time::Instant::now();
    for _ in 0..50 {
        engine.update_source(
            9,
            SourceParams {
                clip: 1,
                group: 5,
                volume: 0.75,
                flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        );
        engine.update_group(5, 1.0, 1.0);
        let _ = engine.source_state(9);
        let _ = engine.dsp_time();
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });
    }
    let main_elapsed = main_start.elapsed();
    REENTRANT_SLEEP_MS.store(0, Ordering::Release);
    stop.store(true, Ordering::Release);
    let blocks = rt_thread.join().unwrap();
    assert!(blocks > 0);
    assert!(
        main_elapsed < std::time::Duration::from_millis(25),
        "main thread stalled for {main_elapsed:?} during a 40ms audio callback pause"
    );

    *REENTRANT_ENGINE.write().unwrap() = None;
}

#[test]
fn rt_command_drain_and_render_allocates_nothing_in_steady_state() {
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 48000,
            dsp_buffer_size: 256,
            ..Default::default()
        },
        false,
    );
    engine.has_device_flag.store(true, Ordering::Release);
    engine.mixer().discard_output = false;
    engine.add_clip(1, Clip::new(1, 48000, vec![0.5; 48000]));
    engine.update_source(
        7,
        SourceParams {
            clip: 1,
            group: 2,
            volume: 0.8,
            flags: source_flags::LOOP | source_flags::KEEP_OUTPUT,
            ..Default::default()
        },
    );
    engine.update_group(2, 0.9, 1.0);
    engine.source_command(
        7,
        AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        },
    );
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });

    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 256 * 2];
    // Warmup first render to install source/group entries.
    render(&mut out, 2);

    // Enqueue steady-state mutations and verify RT drain + render allocates 0 bytes.
    for step in 0..8 {
        engine.update_source(
            7,
            SourceParams {
                clip: 1,
                group: 2,
                volume: 0.25 + step as f32 * 0.05,
                flags: source_flags::LOOP | source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        );
        engine.update_group(2, 0.8, 1.0);
        engine.source_command(
            7,
            AudioSourceCommand {
                kind: command::SEEK,
                time: (step * 100) as f64,
                ..Default::default()
            },
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });
        allocations::start();
        render(&mut out, 2);
        let allocs = allocations::finish();
        assert_eq!(allocs, 0, "step {step} allocated on RT audio thread");
        assert!(out.iter().any(|&s| s != 0.0));
    }
}

#[test]
fn rt_idle_multichannel_source_is_not_rejected_until_playing_in_prologic_mode() {
    let engine = Engine::new_with_output_rules(
        ProjectAudioSettings {
            sample_rate: 48000,
            dsp_buffer_size: 256,
            speaker_mode: mixer::speaker_mode::PROLOGIC,
            ..Default::default()
        },
        false,
        unbound_compat::AudioOutputRules {
            multichannel_voices: true,
            ..Default::default()
        },
    );
    engine.has_device_flag.store(true, Ordering::Release);
    engine.mixer().discard_output = false;
    engine.add_clip(1, Clip::new(4, 48000, vec![0.25; 4 * 4800]));
    let params_3d = SourceParams {
        clip: 1,
        volume: 1.0,
        pitch: 1.0,
        spatial_blend: 1.0,
        spatial_blend_scalar: Some(1.0),
        flags: source_flags::LOOP,
        ..Default::default()
    };
    let params_2d = SourceParams {
        spatial_blend: 0.0,
        spatial_blend_scalar: Some(0.0),
        ..params_3d.clone()
    };
    // Idle 3D multichannel source in Prologic mode must not be rejected on update_source.
    assert_eq!(engine.update_source(11, params_3d.clone()), 0);
    // Attempting to PLAY a 3D multichannel source in Prologic mode is rejected.
    assert_eq!(
        engine.source_command(
            11,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        mixer::INPUT_UNSUPPORTED
    );

    // Start playback in 2D (supported in Prologic), render so the voice is active,
    // then switching the playing multichannel voice to 3D must return INPUT_UNSUPPORTED.
    assert_eq!(engine.update_source(11, params_2d), 0);
    assert_eq!(
        engine.source_command(
            11,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        1
    );
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });
    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 256 * 2];
    render(&mut out, 2);
    assert_eq!(
        engine.update_source(11, params_3d),
        mixer::INPUT_UNSUPPORTED
    );
}

#[test]
fn rt_output_data_after_release_does_not_resurrect_source() {
    let engine = Engine::new(
        ProjectAudioSettings {
            sample_rate: 48000,
            dsp_buffer_size: 256,
            ..Default::default()
        },
        false,
    );
    engine.has_device_flag.store(true, Ordering::Release);
    engine.mixer().discard_output = false;
    engine.add_clip(1, Clip::new(1, 48000, vec![0.5; 4800]));
    assert_eq!(
        engine.update_source(
            42,
            SourceParams {
                clip: 1,
                volume: 1.0,
                flags: source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        ),
        0
    );
    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 256 * 2];
    render(&mut out, 2);

    // Release source, then immediately query output_data before the next RT drain:
    // even with a previously installed KEEP_OUTPUT ring, output_data must return false.
    engine.release_source(42);
    let mut probe = [0.0f32; 8];
    assert!(!engine.output_data(42, 0, &mut probe, -1));
    render(&mut out, 2);

    assert!(engine.mixer().source(42).is_none());
    assert_eq!(engine.source_state(42).main, voice_state::NONE);
}

#[test]
fn plugin_metadata_and_buffer_queries_do_not_deadlock_inside_audio_callback() {
    let engine = Arc::new(Engine::new(ProjectAudioSettings::default(), false));
    // Hold the mixer mutex while another thread executes callback-safe queries.
    let _mixer_guard = engine.mixer();
    let engine_ref = engine.clone();
    let handle = std::thread::spawn(move || {
        let _guard = queue::AudioCallbackGuard::enter();
        let _ = engine_ref.spatializer_plugin_names();
        let _ = engine_ref.spatializer_plugin_name();
        let _ = engine_ref.mixer_effect_names();
        assert!(engine_ref.mixer_effect_params("NonExistent").is_none());
        assert!(engine_ref.mixer_effect_can_be_sidechain_target("Duck Volume"));
        assert!(engine_ref.mixer_effect_can_be_sidechain_target("Receive"));
        assert!(!engine_ref.mixer_effect_can_be_sidechain_target("NonExistent"));
        let mut buf = [0.0f32; 4];
        assert!(!engine_ref.mixer_effect_get_float_buffer_into(1, "NonExistent", "buf", &mut buf));
    });
    handle
        .join()
        .expect("plugin queries must never deadlock on mixer mutex");
}

#[test]
fn deterministic_offline_rendering_remains_bit_exact_through_command_queue() {
    let run = || {
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        );
        assert!(engine.capture_start());
        engine.add_clip(1, Clip::new(1, 48000, vec![0.375; 48000]));
        engine.update_source(
            3,
            SourceParams {
                clip: 1,
                group: 1,
                volume: 0.6,
                pitch: 1.1,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        engine.update_group(1, 0.85, 1.0);
        assert_eq!(
            engine.source_command(
                3,
                AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            ),
            1
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 0.9,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });
        let first = engine
            .capture_render(256 * 2, Vec::new(), 256.0 / 48000.0)
            .unwrap();
        engine.update_source(
            3,
            SourceParams {
                clip: 1,
                group: 1,
                volume: 0.3,
                pitch: 0.9,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        let second = engine
            .capture_render(256 * 2, Vec::new(), 256.0 / 48000.0)
            .unwrap();
        (first.samples, second.samples)
    };
    let (a1, a2) = run();
    let (b1, b2) = run();
    assert_eq!(
        a1.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
        b1.iter().map(|v| v.to_bits()).collect::<Vec<_>>()
    );
    assert_eq!(
        a2.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
        b2.iter().map(|v| v.to_bits()).collect::<Vec<_>>()
    );
    assert!(a1.iter().any(|&v| v != 0.0));
}

#[test]
fn publish_after_mixer_update_skips_unchanged_idle_sources_and_tracks_transitions() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    // 2048-frame clip at 48 kHz so two 1024-frame buffers finish a non-looping voice.
    engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 2048]));
    engine.add_clip(2, Clip::new(1, 48000, vec![0.5; 2048]));

    // Register 200 idle sources and 2 active sources (one one-shot/finite, one looping).
    for h in 100..300u64 {
        engine.update_source(
            h,
            SourceParams {
                clip: 1,
                volume: 1.0,
                pitch: 1.0,
                ..Default::default()
            },
        );
    }
    engine.update_source(
        1,
        SourceParams {
            clip: 1,
            volume: 1.0,
            pitch: 1.0,
            ..Default::default()
        },
    );
    engine.update_source(
        2,
        SourceParams {
            clip: 2,
            volume: 1.0,
            pitch: 1.0,
            flags: source_flags::LOOP,
            ..Default::default()
        },
    );

    // Every idle source reports stopped with is_virtual = 1 (clip assigned) and cmd_queue empty.
    assert!(!engine.cmd_queue.has_pending());
    for h in 100..300u64 {
        let st = engine.source_state(h);
        assert_eq!(st.main, voice_state::NONE);
        assert_eq!(st.is_virtual, 1);
    }

    // With all 202 sources already published and idle, changed-state snapshot emits 0 entries.
    {
        let mut mixer = engine.mixer();
        let mut out = Vec::new();
        mixer.snapshot_source_states_changed(&mut out);
        assert!(
            out.is_empty(),
            "unchanged idle sources must not emit snapshots: got {}",
            out.len()
        );
    }

    // Play both active sources and check play -> advance -> pause -> unpause -> loop -> completion.
    assert_eq!(
        engine.source_command(
            1,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(
        engine.source_command(
            2,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(engine.source_state(1).main, voice_state::PLAYING);
    assert_eq!(engine.source_state(2).main, voice_state::PLAYING);

    // Submit deferred voices via a listener frame, matching engine runtime cadence.
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });

    // Sub-buffer advance (buffers == 0) preserves state without advancing playback.
    engine.advance(0.001);
    assert_eq!(engine.source_state(1).position, 0.0);

    // Advance one 1024-frame DSP buffer: both active voices advance to 1024.
    engine.advance(1024.0 / 48000.0 + 1e-6);
    assert_eq!(engine.source_state(1).main, voice_state::PLAYING);
    assert!((engine.source_state(1).position - 1024.0).abs() < 1e-3);
    assert_eq!(engine.source_state(2).main, voice_state::PLAYING);
    assert!((engine.source_state(2).position - 1024.0).abs() < 1e-3);

    // Pause source 1, advance two buffers: source 1 stays paused at 1024 while source 2 loops.
    assert_eq!(
        engine.source_command(
            1,
            AudioSourceCommand {
                kind: command::PAUSE,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(engine.source_state(1).main, voice_state::PAUSED);
    engine.advance(2048.0 / 48000.0 + 1e-6);
    assert_eq!(engine.source_state(1).main, voice_state::PAUSED);
    assert!((engine.source_state(1).position - 1024.0).abs() < 1e-3);
    assert_eq!(engine.source_state(2).main, voice_state::PLAYING);
    assert!((engine.source_state(2).position - 1024.0).abs() < 1e-3);

    // Unpause source 1 and let it finish naturally; stop source 2 explicitly.
    assert_eq!(
        engine.source_command(
            1,
            AudioSourceCommand {
                kind: command::UNPAUSE,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(engine.source_state(1).main, voice_state::PLAYING);
    engine.advance(2048.0 / 48000.0 + 1e-6);
    assert_eq!(engine.source_state(1).main, voice_state::NONE);
    assert_eq!(engine.source_state(2).main, voice_state::PLAYING);

    assert_eq!(
        engine.source_command(
            2,
            AudioSourceCommand {
                kind: command::STOP,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(engine.source_state(2).main, voice_state::NONE);
    assert_eq!(engine.source_state(2).position, 0.0);

    // After everything stopped and settled, changed-state snapshot is empty again.
    {
        let mut mixer = engine.mixer();
        let mut out = Vec::new();
        mixer.snapshot_source_states_changed(&mut out);
        assert!(out.is_empty());
    }
}

#[test]
fn rt_publish_with_many_idle_sources_tracks_active_transitions_without_allocating() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    engine.mixer().discard_output = false;
    engine.has_device_flag.store(true, Ordering::Release);
    engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 2048]));

    // Pre-register 200 idle sources and 1 active source on the control thread.
    for h in 100..300u64 {
        engine.update_source(
            h,
            SourceParams {
                clip: 1,
                volume: 1.0,
                pitch: 1.0,
                ..Default::default()
            },
        );
    }
    engine.update_source(
        7,
        SourceParams {
            clip: 1,
            volume: 1.0,
            pitch: 1.0,
            ..Default::default()
        },
    );

    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 1024 * 2];
    // Warm up one RT block so all initial commands drain.
    render(&mut out, 2);

    // Enqueue Play on source 7, render two blocks until natural completion, with zero RT allocs.
    assert_eq!(
        engine.source_command(
            7,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        1
    );
    assert_eq!(engine.source_state(7).main, voice_state::PLAYING);
    let _ = engine.frame(&AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    });

    allocations::start();
    render(&mut out, 2);
    let allocs_block1 = allocations::finish();
    assert_eq!(allocs_block1, 0, "block 1 allocated on RT thread");
    assert_eq!(engine.source_state(7).main, voice_state::PLAYING);
    assert!((engine.source_state(7).position - 1024.0).abs() < 1e-3);

    allocations::start();
    render(&mut out, 2);
    let allocs_block2 = allocations::finish();
    assert_eq!(allocs_block2, 0, "block 2 allocated on RT thread");
    assert_eq!(engine.source_state(7).main, voice_state::NONE);
    assert_eq!(engine.source_state(150).main, voice_state::NONE);
    assert_eq!(engine.source_state(150).is_virtual, 1);
}

#[test]
fn rt_component_source_publishes_virtual_state_after_natural_completion() {
    let engine = Engine::new(ProjectAudioSettings::default(), false);
    engine.mixer().discard_output = false;
    engine.has_device_flag.store(true, Ordering::Release);
    engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 2048]));

    // Register a component source (`FILTER` enables component_playback so `completed_main` stays
    // populated until `update_suspension()` clears it on a subsequent `frame()`).
    engine.update_source(
        7,
        SourceParams {
            clip: 1,
            volume: 1.0,
            pitch: 1.0,
            flags: source_flags::FILTER,
            ..Default::default()
        },
    );

    let mut render = engine.build_render_fn();
    let mut out = vec![0.0f32; 1024 * 2];
    render(&mut out, 2);

    assert_eq!(
        engine.source_command(
            7,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        ),
        1
    );
    let frame_pkt = AudioFramePacket {
        listener_volume: 1.0,
        flags: frame_flags::HAS_LISTENER,
        ..Default::default()
    };
    let _ = engine.frame(&frame_pkt);

    // Render 2 blocks (2048 frames) so the non-looping clip finishes naturally at `end == T`.
    render(&mut out, 2);
    render(&mut out, 2);

    // Tick 1 after completion (`mixer.frames == T`): `update_suspension()` releases the stream
    // while retaining `completed_main`, so `has_channel == 0` and `is_virtual == 0`.
    let _ = engine.frame(&frame_pkt);
    allocations::start();
    render(&mut out, 2);
    assert_eq!(allocations::finish(), 0, "post-completion tick 1 allocated");
    let pub_after_tick1 = engine.source_state(7);
    let mix_after_tick1 = engine.mixer().source_state(7);
    assert_eq!(pub_after_tick1.main, mix_after_tick1.main);
    assert_eq!(pub_after_tick1.has_channel, mix_after_tick1.has_channel);
    assert_eq!(pub_after_tick1.is_virtual, mix_after_tick1.is_virtual);
    assert_eq!(
        pub_after_tick1.position.to_bits(),
        mix_after_tick1.position.to_bits()
    );

    // Tick 2 after completion (`mixer.frames > T`): `update_suspension()` clears `completed_main`,
    // transitioning the idle source back to `is_virtual == 1`. PublishedState must match Mixer.
    let _ = engine.frame(&frame_pkt);
    allocations::start();
    render(&mut out, 2);
    assert_eq!(allocations::finish(), 0, "post-completion tick 2 allocated");
    let pub_after_tick2 = engine.source_state(7);
    let mix_after_tick2 = engine.mixer().source_state(7);
    assert_eq!(pub_after_tick2.main, voice_state::NONE);
    assert_eq!(pub_after_tick2.has_channel, 0);
    assert_eq!(pub_after_tick2.is_virtual, 1);
    assert_eq!(pub_after_tick2.main, mix_after_tick2.main);
    assert_eq!(pub_after_tick2.has_channel, mix_after_tick2.has_channel);
    assert_eq!(pub_after_tick2.is_virtual, mix_after_tick2.is_virtual);
    assert_eq!(
        pub_after_tick2.position.to_bits(),
        mix_after_tick2.position.to_bits()
    );
}
