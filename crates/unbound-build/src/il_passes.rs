//! Shared mobile Cecil IL compatibility pass driver (`Unbound.Host` `rewrite-mobile-assemblies`).
//!
//! Runs all 9 desktop Cecil IL passes (`ModuleNestedTypes`, `GenericConstraints`, `AccessChecks`,
//! `NativeCallbacks`, `FrameworkShims`, `NumberFormatShims`, `WideFloats`, `LifetimeChecks`,
//! `MissingImplementations`) over staged Android and iOS game & precompiled plugin assemblies at
//! build time, emitting `Unbound.EngineMath.dll` whenever `WideFloats` widens math calls for the
//! project's Unity family.

use anyhow::{Context, Result};
use serde::Deserialize;
use serde_json::json;
use std::path::{Path, PathBuf};

/// Summary returned by `Unbound.Host`'s `rewrite-mobile-assemblies` pass pipeline.
#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MobileIlRewriteReport {
    pub rewritten: usize,
    #[serde(default)]
    pub passes_executed: Vec<String>,
    #[serde(default)]
    pub engine_math_dll: Option<String>,
}

/// Expected ordered list of all 11 Cecil IL passes executed on mobile assemblies.
pub const ALL_MOBILE_IL_PASSES: [&str; 11] = [
    "ModuleNestedTypes",
    "GenericConstraints",
    "AccessChecks",
    "NativeCallbacks",
    "FrameworkShims",
    "NumberFormatShims",
    "WideFloats",
    "LifetimeChecks",
    "MissingImplementations",
    "GenericInterfaceDelegates",
    "GenericRecursionCycleBreaker",
];

/// Runs all 11 Cecil IL passes from `Unbound.Host` on staged game and plugin DLLs under
/// `managed_dir`.
pub fn rewrite_mobile_assemblies(
    runtime: &unbound_host::ManagedRuntime,
    platform: &str,
    managed_dir: &Path,
    facade_dir: Option<&Path>,
    unity_release: &str,
    search_dirs: &[PathBuf],
    plugin_dll_names: &[String],
) -> Result<MobileIlRewriteReport> {
    if !managed_dir.is_dir() {
        return Ok(MobileIlRewriteReport::default());
    }
    let dirs: Vec<String> = search_dirs
        .iter()
        .filter(|d| d.is_dir())
        .map(|d| d.to_string_lossy().into_owned())
        .collect();
    let facade_str = facade_dir
        .filter(|d| d.is_dir())
        .map(|d| d.to_string_lossy().into_owned())
        .unwrap_or_default();

    let resp: MobileIlRewriteReport = runtime
        .call(
            "rewrite-mobile-assemblies",
            &json!({
                "directory": managed_dir.to_string_lossy(),
                "searchDirectories": dirs,
                "facadeDir": facade_str,
                "unityRelease": unity_release,
                "platform": platform,
                "pluginDllNames": plugin_dll_names,
            }),
        )
        .with_context(|| format!("rewriting {platform} game assemblies with Cecil IL passes"))?;

    if resp.rewritten > 0 || resp.engine_math_dll.is_some() {
        println!(
            "Applied {} Cecil IL passes to {} {platform} game/plugin assembly(ies){}",
            resp.passes_executed.len(),
            resp.rewritten,
            resp.engine_math_dll
                .as_deref()
                .map(|m| format!(" (+ {m})"))
                .unwrap_or_default(),
        );
    }
    Ok(resp)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mobile_il_pass_list_matches_all_mobile_passes() {
        assert_eq!(ALL_MOBILE_IL_PASSES.len(), 11);
        assert_eq!(
            ALL_MOBILE_IL_PASSES,
            [
                "ModuleNestedTypes",
                "GenericConstraints",
                "AccessChecks",
                "NativeCallbacks",
                "FrameworkShims",
                "NumberFormatShims",
                "WideFloats",
                "LifetimeChecks",
                "MissingImplementations",
                "GenericInterfaceDelegates",
                "GenericRecursionCycleBreaker",
            ]
        );
    }
}
