//! The native side of a running game: the API the managed engine calls, the game's preparation and
//! its frame loop. Rendering and windowing live in `unbound-app`.
pub use unbound_audio as audio;
pub mod baked_gi;
pub mod bundles;
pub mod clipboard;
pub mod config;
pub mod content_build;
pub mod cursor;
pub mod display;
pub mod editor_gui_ffi;
pub mod editor_gui_ubi1;
pub mod editor_resources;
pub mod fonts;
pub mod game;
pub mod gamepads;
pub mod graphics_device;
pub mod ime;
pub mod imported_prefabs;
pub mod keyboard_config;
pub mod light_transport;
pub mod lighting;
pub mod mac_sysinfo;
pub mod models;
pub mod native_api;
pub use unbound_plugin_api as plugin_api;
mod plugin_import;
pub mod presentation;
pub mod prewarm;
pub mod realtime_gi;
pub use unbound_render::commands as render_commands;
pub use unbound_render::frame_debugger;
pub use unbound_render::protocol as render_protocol;
pub mod scene_prefetch;
pub mod scripted;
pub mod shader_declarations;
pub mod sprite_atlases;
pub mod standalone_pack;
pub use unbound_graphics::stage_profile;
mod asset_watch;
pub mod state;
pub mod video;
pub mod view;
pub mod watch;

pub use config::GameOptions;
pub use game::{
    DEFINES_VARIABLE, FRAME_STATUS_ENTERING_PLAY, FRAME_STATUS_PAUSED, FRAME_STATUS_PLAYING,
    FrameInput, Game, KeyEvent, PenEvent, SCRIPT_RELOAD_VARIABLE, SESSION_STATE_FILE_VARIABLE,
    STARTUP_COMPILE_RELAUNCHES_VARIABLE, has_custom_editor_windows, hierarchy_revision,
    play_state_flags, restart_in_debug, restart_requested, scripting_define_overrides,
    startup_compile_restart_requested, take_session_state_snapshot,
};
pub use native_api::{LogSink, set_log_sink};
pub use plugin_import::{prepare_plugins, prepare_plugins_and_scan};
pub use scripted::ScriptedInput;
