//! Compatibility profiles: everything that differs between Unity releases.
//!
//! Unity releases are grouped by family, `MAJOR.MINOR` (`6000.0`, `2022.3`, ...): every patch of a
//! family is one version for compatibility purposes (see [`crate::MeasuredFamily`]). A profile
//! covers one family: its data tables (defines, compiler options) are captured from one real
//! Editor release of the family (its `release`) and live in `data/profiles/unity-<major>.<minor>.json`;
//! every project on the family uses them. What an installation ships (which engine module
//! assemblies) is a fact of that installation, not of the family ([`ProfileData::module_defines`]).
//! A family without tables uses the nearest one (the newest older family, else the oldest newer
//! one). Behaviour switches are [`Feature`]s with the first
//! release that has them. Code asks [`Profile::has`] instead of comparing versions itself.
use crate::version::UnityVersion;
use serde::Deserialize;
use std::collections::BTreeMap;

/// Per-family tables, `data/profiles/unity-<family>.json`.
#[derive(Debug, Clone, Deserialize)]
pub struct ProfileData {
    pub family: String,
    /// The Editor release the tables were captured from. Its files (reference assemblies,
    /// built-in resources and packages) serve every project the profile covers.
    pub release: String,
    #[serde(default)]
    pub source: String,
    /// Engine defines every assembly gets regardless of platform.
    pub common: Vec<String>,
    /// Defines of the active build target, by build target group name.
    pub platforms: BTreeMap<String, Vec<String>>,
    /// Scripting backend and API compatibility level defines (.NET Framework).
    pub scripting: Vec<String>,
    /// The same at the .NET Standard 2.1 API compatibility level.
    pub scripting_net_standard: Vec<String>,
    /// What the Editor adds when it compiles for Play mode.
    pub editor: Vec<String>,
    /// Added to assemblies that only build for the Editor platform.
    pub editor_only_assembly: Vec<String>,
    /// Defines of built-in modules (`ENABLE_TILEMAP`, ...).
    pub modules: Vec<String>,
    /// Language level defines (`CSHARP_7_3_OR_NEWER`).
    pub language: Vec<String>,
    pub language_version: String,
    pub compiler_options: Vec<String>,
    /// The BCL reference directory inside `Editor/Data`.
    pub bcl: String,
    /// The assemblies of `bcl` the Editor references (with every facade); the rest of the
    /// directory (Mono's extras, cscompmgd, ...) is not visible to scripts.
    pub bcl_assemblies: Vec<String>,
    pub source_generators: Vec<String>,
    /// Script assemblies the Editor does not IL post-process (its safe-mode list).
    #[serde(default)]
    pub skip_code_gen: Vec<String>,
    /// Defines of the tables above that exist only with an engine module assembly
    /// (`ENABLE_UNITY_CONSENT` → `UnityEngine.UnityConsentModule`). Which modules an installation
    /// ships is a fact of that installation, not of the family: a 6000.0 patch before a module
    /// was added lacks its assembly and its define, so [`Profile::engine_defines`] leaves the
    /// define out when the installation the project compiles against has no such assembly. A
    /// define is listed only where an installation without the module is known to lack the
    /// define too: a define whose API a module holds does not follow it in general (the 6000.6.3f1
    /// Editor defines `ENABLE_VR`, whose `XRSettings` the 6000.0 VR module holds, without a VR
    /// module).
    #[serde(default)]
    pub module_defines: BTreeMap<String, String>,
}

/// Player Settings' active input handling (`activeInputHandler`): the legacy Input Manager, the
/// Input System package, or both. It decides the input defines and which input APIs work.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum InputHandling {
    #[default]
    InputManager,
    InputSystem,
    Both,
}

impl InputHandling {
    /// The `activeInputHandler` value (0, 1, 2; anything else is the Input Manager, as Unity reads it).
    pub fn from_setting(value: i64) -> Self {
        match value {
            1 => InputHandling::InputSystem,
            2 => InputHandling::Both,
            _ => InputHandling::InputManager,
        }
    }

    /// The defines the Editor emits for it, in its order (they take the place of the profile's
    /// `ENABLE_LEGACY_INPUT_MANAGER` among the module defines).
    pub fn defines(self) -> &'static [&'static str] {
        match self {
            InputHandling::InputManager => &["ENABLE_LEGACY_INPUT_MANAGER"],
            InputHandling::InputSystem => &["ENABLE_INPUT_SYSTEM"],
            InputHandling::Both => &["ENABLE_INPUT_SYSTEM", "ENABLE_LEGACY_INPUT_MANAGER"],
        }
    }
}

/// Named behaviour switches. Add one whenever Unity changes behaviour or API between releases.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Feature {
    /// `Rigidbody.linearVelocity` / `linearDamping` (6000.0); `velocity`/`drag` are obsolete aliases.
    RigidbodyLinearVelocity,
    /// `Object.FindObjectsByType` / `FindFirstObjectByType` (2021.3.18+, 2022.2+).
    FindObjectsByType,
    /// `Awaitable` async API (2023.1+).
    Awaitable,
    /// Text serialization writes `m_EditorClassIdentifier` and `serializedVersion` as in 6000.
    PrefabInstanceRemovedGameObjects,
    /// uGUI and TextMeshPro ship as one built-in package `com.unity.ugui` 2.0 (2023.2+).
    UguiContainsTextMeshPro,
    /// `InstantiateAsync` (2022.3.20+, 2023.3+).
    InstantiateAsync,
    /// Every assembly references `UnityEngine.UI`/`UnityEditor.UI` (uGUI left the engine in 2019.2).
    ImplicitUguiReferences,
    /// Editor-only assemblies reference the Test Runner and NUnit without naming them.
    ImplicitTestRunnerReferences,
}

impl Feature {
    pub const ALL: [Feature; 8] = [
        Feature::ImplicitUguiReferences,
        Feature::ImplicitTestRunnerReferences,
        Feature::RigidbodyLinearVelocity,
        Feature::FindObjectsByType,
        Feature::Awaitable,
        Feature::PrefabInstanceRemovedGameObjects,
        Feature::UguiContainsTextMeshPro,
        Feature::InstantiateAsync,
    ];

    /// The first release with the feature.
    pub fn since(self) -> UnityVersion {
        match self {
            Feature::RigidbodyLinearVelocity => UnityVersion::new(6000, 0, 0),
            Feature::FindObjectsByType => UnityVersion::new(2021, 3, 18),
            Feature::Awaitable => UnityVersion::new(2023, 1, 0),
            Feature::PrefabInstanceRemovedGameObjects => UnityVersion::new(2022, 1, 0),
            Feature::UguiContainsTextMeshPro => UnityVersion::new(2023, 2, 0),
            Feature::InstantiateAsync => UnityVersion::new(2022, 3, 20),
            Feature::ImplicitUguiReferences => UnityVersion::new(2019, 2, 0),
            Feature::ImplicitTestRunnerReferences => UnityVersion::new(2019, 2, 0),
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            Feature::RigidbodyLinearVelocity => "RigidbodyLinearVelocity",
            Feature::FindObjectsByType => "FindObjectsByType",
            Feature::Awaitable => "Awaitable",
            Feature::PrefabInstanceRemovedGameObjects => "PrefabInstanceRemovedGameObjects",
            Feature::UguiContainsTextMeshPro => "UguiContainsTextMeshPro",
            Feature::InstantiateAsync => "InstantiateAsync",
            Feature::ImplicitUguiReferences => "ImplicitUguiReferences",
            Feature::ImplicitTestRunnerReferences => "ImplicitTestRunnerReferences",
        }
    }
}

/// How game code is compiled.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CompileMode {
    /// As the Editor compiles for Play mode: `UNITY_EDITOR` and the active target's defines.
    EditorPlayMode,
    /// As a development Player of the active target is compiled.
    Player,
}

#[derive(Debug, Clone)]
pub struct Profile {
    pub version: UnityVersion,
    pub data: ProfileData,
    /// True when the release's family has no tables and the nearest family's are used.
    pub approximate: bool,
}

/// The bundled tables, keyed by family `<major>.<minor>`.
const BUNDLED: &[(&str, &str)] = &[(
    "6000.0",
    include_str!("../../../data/profiles/unity-6000.0.json"),
)];

/// The objects of the release's built-in resource files, by file id (see tools/builtin-resources).
const BUILTINS: &[(&str, &str)] = &[(
    "6000.0",
    include_str!("../../../data/profiles/builtin-6000.0.json"),
)];

/// The `ProjectSettings/InputManager.asset` generators by family (Unity 6000.0.71f1,
/// `tests/projects/inputdefaults`).
const INPUT_MANAGER_DEFAULTS: &[(&str, fn() -> &'static str)] =
    &[("6000.0", crate::input_manager::default_6000_0)];

/// A bundled table's family.
fn parse_key(key: &str) -> (u32, u32) {
    let mut parts = key
        .split('.')
        .map(|p| p.parse::<u32>().expect("profile key is numeric"));
    let major = parts.next().expect("profile key has a major version");
    let minor = parts.next().expect("profile key has a minor version");
    assert!(parts.next().is_none(), "profile key `{key}` is a family");
    (major, minor)
}

/// The entry of `tables` for `version`: its family's, else the nearest family's (the newest older
/// one, else the oldest newer one). True when it is not the release's own family.
fn select<T: Copy>(tables: &[(&str, T)], version: UnityVersion) -> Option<(T, bool)> {
    let mut families: Vec<((u32, u32), T)> = tables
        .iter()
        .map(|(key, value)| (parse_key(key), *value))
        .collect();
    let family = version.family();
    if let Some(&(_, value)) = families.iter().find(|(f, _)| *f == family) {
        return Some((value, false));
    }
    families.sort_by_key(|(f, _)| *f);
    let older = families.iter().rev().find(|(f, _)| *f < family);
    let newer = families.iter().find(|(f, _)| *f > family);
    older.or(newer).map(|&(_, value)| (value, true))
}

impl Profile {
    /// The profile for a release: see the module documentation for which tables it gets.
    pub fn for_version(version: UnityVersion) -> anyhow::Result<Self> {
        let (json, approximate) = select(BUNDLED, version)
            .ok_or_else(|| anyhow::anyhow!("no compatibility profiles are bundled"))?;
        let data: ProfileData = serde_json::from_str(json)?;
        Ok(Self {
            version,
            approximate,
            data,
        })
    }

    /// The Editor release whose files serve this profile's projects.
    pub fn release(&self) -> UnityVersion {
        self.data
            .release
            .parse()
            .expect("a bundled profile names a valid release")
    }

    /// `{"extra": {fileId: {class, name}}, "default": {...}}` of the profile's family.
    pub fn builtin_resources(&self) -> &'static str {
        select(BUILTINS, self.release()).map_or("{}", |(json, _)| json)
    }

    /// The Input Manager settings file (its default axes) the Editor writes where a project has
    /// none.
    pub fn default_input_manager(&self) -> &'static str {
        select(INPUT_MANAGER_DEFAULTS, self.release()).map_or("", |(render, _)| render())
    }

    pub fn has(&self, feature: Feature) -> bool {
        self.version >= feature.since()
    }

    /// The shader keyword metadata rules of this project's release family (None: keyword spaces
    /// of project shaders are unknown, see [`crate::ShaderKeywordRules`]).
    pub fn shader_keyword_rules(&self) -> Option<crate::ShaderKeywordRules> {
        crate::ShaderKeywordRules::for_release(self.version)
    }

    /// `UNITY_6000_0_71`, `UNITY_6000_0`, `UNITY_6000` and every `UNITY_X_Y_OR_NEWER` up to this
    /// release, in the Editor's order.
    pub fn version_defines(&self) -> Vec<String> {
        let v = self.version;
        let mut out = vec![
            format!("UNITY_{}_{}_{}", v.major, v.minor, v.patch),
            format!("UNITY_{}_{}", v.major, v.minor),
            format!("UNITY_{}", v.major),
        ];
        // Release families Unity emits `_OR_NEWER` symbols for: (year, last minor).
        const FAMILIES: &[(u32, u32, u32)] = &[
            (5, 3, 6),
            (2017, 1, 4),
            (2018, 1, 4),
            (2019, 1, 4),
            (2020, 1, 3),
            (2021, 1, 3),
            (2022, 1, 3),
            (2023, 1, 3),
        ];
        for &(year, first, last) in FAMILIES {
            for minor in first..=last {
                if (year, minor) <= (v.major, v.minor) {
                    out.push(format!("UNITY_{year}_{minor}_OR_NEWER"));
                }
            }
        }
        if v.major >= 6000 {
            for minor in 0..=v.minor {
                out.push(format!("UNITY_6000_{minor}_OR_NEWER"));
            }
        }
        out
    }

    /// The defines an assembly is compiled with, before the project's own scripting defines and
    /// the assembly's `versionDefines`. `has_engine_module` answers whether the installation the
    /// project compiles against has an engine module assembly (`UnityEngine.IdentifiersModule`):
    /// a [`ProfileData::module_defines`] define is left out without its module.
    pub fn engine_defines(
        &self,
        mode: CompileMode,
        target_group: &str,
        editor_only_assembly: bool,
        net_standard: bool,
        input: InputHandling,
        has_engine_module: &dyn Fn(&str) -> bool,
    ) -> Vec<String> {
        let d = &self.data;
        let mut out = self.version_defines();
        out.extend(d.common.iter().cloned());
        let (platform_key, standalone_os) = match target_group {
            "iPhone" => ("iOS", None),
            "StandaloneLinux64" => ("Standalone", Some("LINUX")),
            "StandaloneWindows64" => ("Standalone", Some("WIN")),
            "StandaloneOSX" => ("Standalone", Some("OSX")),
            other => (other, None),
        };
        for define in d.platforms.get(platform_key).into_iter().flatten() {
            match (standalone_os, define.as_str()) {
                (Some("WIN"), "PLATFORM_STANDALONE_LINUX") => {
                    out.push("PLATFORM_STANDALONE_WIN".into())
                }
                (Some("WIN"), "UNITY_STANDALONE_LINUX") => out.push("UNITY_STANDALONE_WIN".into()),
                (Some("WIN"), "UNITY_STANDALONE_LINUX_API") => {}
                (Some("OSX"), "PLATFORM_STANDALONE_LINUX") => {
                    out.push("PLATFORM_STANDALONE_OSX".into())
                }
                (Some("OSX"), "UNITY_STANDALONE_LINUX") => out.push("UNITY_STANDALONE_OSX".into()),
                (Some("OSX"), "UNITY_STANDALONE_LINUX_API") => {}
                _ => out.push(define.clone()),
            }
        }
        // Editor-only assemblies build against .NET Framework whatever the level.
        if net_standard && !editor_only_assembly {
            out.extend(d.scripting_net_standard.iter().cloned());
        } else {
            out.extend(d.scripting.iter().cloned());
        }
        if mode == CompileMode::EditorPlayMode {
            // The profile lists the Linux Editor's defines; the Editor of this OS names itself.
            out.extend(d.editor.iter().map(|define| match define.as_str() {
                "UNITY_EDITOR_LINUX" => EDITOR_OS_DEFINE.to_string(),
                _ => define.clone(),
            }));
        } else {
            out.push("DEVELOPMENT_BUILD".into());
        }
        for module in &d.modules {
            if module == "ENABLE_LEGACY_INPUT_MANAGER" {
                out.extend(input.defines().iter().map(|d| d.to_string()));
            } else {
                out.push(module.clone());
            }
        }
        if editor_only_assembly {
            out.extend(d.editor_only_assembly.iter().cloned());
        }
        out.retain(|define| {
            d.module_defines
                .get(define)
                .is_none_or(|module| has_engine_module(module))
        });
        dedup_in_order(&mut out);
        out
    }

    /// Language defines go last, after the project's scripting defines, as the Editor orders them.
    pub fn language_defines(&self) -> &[String] {
        &self.data.language
    }
}

/// The define the Editor of this OS adds (`UNITY_EDITOR_OSX` in the macOS Editor).
const EDITOR_OS_DEFINE: &str = if cfg!(target_os = "macos") {
    "UNITY_EDITOR_OSX"
} else if cfg!(windows) {
    "UNITY_EDITOR_WIN"
} else {
    "UNITY_EDITOR_LINUX"
};

fn dedup_in_order(list: &mut Vec<String>) {
    let mut seen = std::collections::HashSet::new();
    list.retain(|item| seen.insert(item.clone()));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn version_defines_match_the_editor() {
        let profile = Profile::for_version("6000.0.71f1".parse().unwrap()).unwrap();
        let defines = profile.version_defines();
        assert_eq!(
            &defines[..4],
            [
                "UNITY_6000_0_71",
                "UNITY_6000_0",
                "UNITY_6000",
                "UNITY_5_3_OR_NEWER"
            ]
        );
        assert_eq!(defines.last().unwrap(), "UNITY_6000_0_OR_NEWER");
        assert_eq!(defines.len(), 32);
        assert!(!profile.approximate);
        assert!(profile.has(Feature::RigidbodyLinearVelocity));
    }

    #[test]
    fn play_mode_names_the_editor_of_this_os() {
        let profile = Profile::for_version("6000.0.71f1".parse().unwrap()).unwrap();
        let defines = profile.engine_defines(
            CompileMode::EditorPlayMode,
            "Android",
            false,
            true,
            InputHandling::InputManager,
            &|_| true,
        );
        let os: Vec<_> = defines
            .iter()
            .filter(|d| d.starts_with("UNITY_EDITOR_") && d != &"UNITY_EDITOR_64")
            .collect();
        assert_eq!(os, [EDITOR_OS_DEFINE]);
    }

    #[test]
    fn input_handling_selects_the_input_defines() {
        let profile = Profile::for_version("6000.0.71f1".parse().unwrap()).unwrap();
        let defines = |input| {
            profile.engine_defines(
                CompileMode::EditorPlayMode,
                "Standalone",
                false,
                true,
                input,
                &|_| true,
            )
        };
        let legacy = defines(InputHandling::InputManager);
        assert!(legacy.contains(&"ENABLE_LEGACY_INPUT_MANAGER".to_string()));
        assert!(!legacy.contains(&"ENABLE_INPUT_SYSTEM".to_string()));
        // The Editor's order (tests/projects/input's Bee record): after ENABLE_TIMELINE.
        let new = defines(InputHandling::InputSystem);
        let at = new.iter().position(|d| d == "ENABLE_TIMELINE").unwrap();
        assert_eq!(new[at + 1], "ENABLE_INPUT_SYSTEM");
        assert!(!new.contains(&"ENABLE_LEGACY_INPUT_MANAGER".to_string()));
        let both = defines(InputHandling::Both);
        let at = both.iter().position(|d| d == "ENABLE_TIMELINE").unwrap();
        assert_eq!(
            both[at + 1..at + 3],
            ["ENABLE_INPUT_SYSTEM", "ENABLE_LEGACY_INPUT_MANAGER"]
        );
        assert_eq!(InputHandling::from_setting(1), InputHandling::InputSystem);
        assert_eq!(InputHandling::from_setting(7), InputHandling::InputManager);
    }

    #[test]
    fn a_family_uses_its_tables_and_measured_answers_for_every_patch() {
        let profile = Profile::for_version("6000.0.23f1".parse().unwrap()).unwrap();
        assert!(!profile.approximate);
        // Every patch of the family gets the family's measured answers.
        assert_eq!(
            profile.shader_keyword_rules(),
            Some(crate::ShaderKeywordRules::Unity6000_0)
        );
        assert_eq!(profile.release().to_string(), "6000.0.71f1");
        assert_eq!(profile.version_defines()[0], "UNITY_6000_0_23");
        // Another family is another version: the nearest tables, no measured answers.
        let other = Profile::for_version("6000.3.0f1".parse().unwrap()).unwrap();
        assert!(other.approximate);
        assert_eq!(other.shader_keyword_rules(), None);
    }

    #[test]
    fn standalone_target_variants_select_target_os_defines() {
        let profile = Profile::for_version("6000.0.71f1".parse().unwrap()).unwrap();
        let defines = |target| {
            profile.engine_defines(
                CompileMode::Player,
                target,
                false,
                true,
                InputHandling::InputManager,
                &|_| true,
            )
        };

        let win = defines("StandaloneWindows64");
        assert!(win.contains(&"UNITY_STANDALONE".to_string()));
        assert!(win.contains(&"UNITY_64".to_string()));
        assert!(win.contains(&"UNITY_STANDALONE_WIN".to_string()));
        assert!(win.contains(&"PLATFORM_STANDALONE_WIN".to_string()));
        assert!(!win.contains(&"UNITY_STANDALONE_LINUX".to_string()));
        assert!(!win.contains(&"PLATFORM_STANDALONE_LINUX".to_string()));
        assert!(!win.contains(&"UNITY_STANDALONE_LINUX_API".to_string()));

        let osx = defines("StandaloneOSX");
        assert!(osx.contains(&"UNITY_STANDALONE".to_string()));
        assert!(osx.contains(&"UNITY_64".to_string()));
        assert!(osx.contains(&"UNITY_STANDALONE_OSX".to_string()));
        assert!(osx.contains(&"PLATFORM_STANDALONE_OSX".to_string()));
        assert!(!osx.contains(&"UNITY_STANDALONE_LINUX".to_string()));
        assert!(!osx.contains(&"UNITY_STANDALONE_WIN".to_string()));
        assert!(!osx.contains(&"UNITY_STANDALONE_LINUX_API".to_string()));

        let linux = defines("StandaloneLinux64");
        assert!(linux.contains(&"UNITY_STANDALONE".to_string()));
        assert!(linux.contains(&"UNITY_64".to_string()));
        assert!(linux.contains(&"UNITY_STANDALONE_LINUX".to_string()));
        assert!(!linux.contains(&"UNITY_STANDALONE_WIN".to_string()));
        assert!(!linux.contains(&"UNITY_STANDALONE_OSX".to_string()));
    }

    #[test]
    fn the_family_wins_then_the_nearest_family() {
        let tables = [("2022.3", "a"), ("6000.0", "b"), ("6000.3", "d")];
        let pick = |v: &str| select(&tables, v.parse().unwrap());
        assert_eq!(pick("6000.0.40f1"), Some(("b", false)));
        assert_eq!(pick("6000.0.0f1"), Some(("b", false)));
        assert_eq!(pick("6000.2.5f1"), Some(("b", true)));
        assert_eq!(pick("6000.5.0f1"), Some(("d", true)));
        assert_eq!(pick("2021.3.1f1"), Some(("a", true)));
        assert_eq!(pick("2019.4.1f1"), Some(("a", true)));
    }

    #[test]
    fn module_defines_follow_the_installed_module_assemblies() {
        let profile = Profile::for_version("6000.0.67f1".parse().unwrap()).unwrap();
        let module_defines = [
            ("ENABLE_UNITY_CONSENT", "UnityEngine.UnityConsentModule"),
            (
                "ENABLE_UNITY_CLOUD_IDENTIFIERS",
                "UnityEngine.IdentifiersModule",
            ),
        ];
        for (define, module) in module_defines {
            assert_eq!(
                profile.data.module_defines.get(define).map(String::as_str),
                Some(module)
            );
        }
        let defines = |has: &dyn Fn(&str) -> bool| {
            profile.engine_defines(
                CompileMode::EditorPlayMode,
                "Android",
                false,
                false,
                InputHandling::InputManager,
                has,
            )
        };
        let full = defines(&|_| true);
        let has = |list: &[String], d: &str| list.iter().any(|x| x == d);
        assert!(has(&full, "ENABLE_UNITY_CONSENT"));
        assert!(has(&full, "ENABLE_UNITY_CLOUD_IDENTIFIERS"));
        // An installation without the two modules (an earlier 6000.0 patch): only those two go.
        let without = defines(&|m| !module_defines.iter().any(|(_, module)| *module == m));
        let removed: Vec<&String> = full.iter().filter(|d| !without.contains(d)).collect();
        assert_eq!(
            removed,
            ["ENABLE_UNITY_CONSENT", "ENABLE_UNITY_CLOUD_IDENTIFIERS"]
        );
        // One module present, the other absent.
        let consent_only = defines(&|m| m != "UnityEngine.IdentifiersModule");
        assert!(has(&consent_only, "ENABLE_UNITY_CONSENT"));
        assert!(!has(&consent_only, "ENABLE_UNITY_CLOUD_IDENTIFIERS"));
        // Only the measured ties depend on the installation: without any engine module only the
        // two go. A define whose API a module holds stays without it (the 6000.6.3f1 Editor
        // defines ENABLE_VR without a VR module).
        let none = defines(&|_| false);
        let removed: Vec<&String> = full.iter().filter(|d| !none.contains(d)).collect();
        assert_eq!(
            removed,
            ["ENABLE_UNITY_CONSENT", "ENABLE_UNITY_CLOUD_IDENTIFIERS"]
        );
        for define in [
            "ENABLE_VR",
            "ENABLE_AUDIO",
            "ENABLE_CLOUD_SERVICES",
            "ENABLE_CACHING",
            "ENABLE_MONO",
            "ENABLE_PROFILER",
        ] {
            assert!(has(&none, define), "{define}");
        }
        // Every module entry names a define of the tables (Android's or Standalone's) and an
        // engine module assembly.
        let standalone = profile.engine_defines(
            CompileMode::EditorPlayMode,
            "Standalone",
            false,
            false,
            InputHandling::InputManager,
            &|_| true,
        );
        for (define, module) in &profile.data.module_defines {
            assert!(has(&full, define) || has(&standalone, define), "{define}");
            assert!(
                module.starts_with("UnityEngine.") && module.ends_with("Module"),
                "{module}"
            );
        }
    }

    #[test]
    fn older_release_uses_nearest_profile_but_own_defines() {
        let profile = Profile::for_version("2022.3.10f1".parse().unwrap()).unwrap();
        assert!(profile.approximate);
        assert!(!profile.has(Feature::RigidbodyLinearVelocity));
        assert_eq!(
            profile.version_defines().last().unwrap(),
            "UNITY_2022_3_OR_NEWER"
        );
    }

    #[test]
    fn ios_player_defines_include_unity_ios_and_exclude_unity_editor() {
        let profile = Profile::for_version("6000.0.71f1".parse().unwrap()).unwrap();
        let ios = profile.engine_defines(
            CompileMode::Player,
            "iOS",
            false,
            false,
            InputHandling::InputManager,
            &|_| true,
        );
        let iphone = profile.engine_defines(
            CompileMode::Player,
            "iPhone",
            false,
            false,
            InputHandling::InputManager,
            &|_| true,
        );
        assert_eq!(ios, iphone);
        assert!(ios.iter().any(|d| d == "UNITY_IOS"));
        assert!(ios.iter().any(|d| d == "UNITY_IPHONE"));
        assert!(ios.iter().any(|d| d == "PLATFORM_IOS"));
        assert!(!ios.iter().any(|d| d == "UNITY_EDITOR"));
    }
}
