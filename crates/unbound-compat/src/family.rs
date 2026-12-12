//! Release families with measured behaviour.
//!
//! Unity releases are grouped by `MAJOR.MINOR`: every release of a family (`6000.0.0f1`,
//! `6000.0.67f1`, `6000.0.71f1`, its betas and patch releases) is one version for compatibility
//! purposes. A family's answers are measured on one Editor release of it and serve every release
//! of the family; another family (`6000.1`, `6000.3`) is a different version and gets its own
//! answers once it is measured. A release outside every measured family keeps each gate's
//! unmeasured behaviour (a fallback, or a loud failure).
use crate::version::UnityVersion;

/// The default measured Unity release family and release string.
pub const DEFAULT_FAMILY: &str = "6000.0";
pub const DEFAULT_RELEASE: &str = "6000.0.71f1";

/// A release family whose behaviour Unbound has measured.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum MeasuredFamily {
    /// Unity 6000.0, measured on the 6000.0.71f1 Editor.
    Unity6000_0,
}

/// Each measured family with the release its answers were measured on.
const MEASURED: &[(MeasuredFamily, UnityVersion)] =
    &[(MeasuredFamily::Unity6000_0, UnityVersion::new(6000, 0, 71))];

impl MeasuredFamily {
    /// The measured family `version` belongs to; None outside every measured family.
    pub fn of(version: UnityVersion) -> Option<Self> {
        MEASURED
            .iter()
            .find(|(_, release)| release.family() == version.family())
            .map(|(family, _)| *family)
    }

    /// The measured family matching a `MAJOR.MINOR` string (e.g. `"6000.0"`); None outside every
    /// measured family.
    pub fn from_family(family: &str) -> Option<Self> {
        let (major, minor) = family.split_once('.')?;
        let major: u32 = major.parse().ok()?;
        let minor: u32 = minor.parse().ok()?;
        MEASURED
            .iter()
            .find(|(_, release)| release.family() == (major, minor))
            .map(|(f, _)| *f)
    }

    /// The `MAJOR.MINOR` family string (e.g. `"6000.0"`).
    pub fn family_str(self) -> &'static str {
        match self {
            MeasuredFamily::Unity6000_0 => DEFAULT_FAMILY,
        }
    }

    /// The Editor release the family's answers were measured on (for messages and references).
    pub fn release(self) -> UnityVersion {
        MEASURED
            .iter()
            .find(|(family, _)| *family == self)
            .map(|(_, release)| *release)
            .expect("every measured family names its release")
    }
}

impl UnityVersion {
    /// The measured family of this release (see [`MeasuredFamily`]).
    pub fn measured_family(&self) -> Option<MeasuredFamily> {
        MeasuredFamily::of(*self)
    }

    /// Multiplayer Play Mode 1.5.0 starts the virtual Editor in Edit mode.
    pub fn virtual_player_edit_mode(&self) -> bool {
        self.measured_family() == Some(MeasuredFamily::Unity6000_0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn family(v: &str) -> Option<MeasuredFamily> {
        v.parse::<UnityVersion>().unwrap().measured_family()
    }

    #[test]
    fn every_release_of_a_family_is_one_version() {
        for release in [
            "6000.0.0f1",
            "6000.0.0b16",
            "6000.0.62f1",
            "6000.0.67f1",
            "6000.0.71f1",
            "6000.0.71f2",
            "6000.0.71p1",
            "6000.0.99f1",
        ] {
            assert_eq!(
                family(release),
                Some(MeasuredFamily::Unity6000_0),
                "{release}"
            );
        }
        assert_eq!(
            MeasuredFamily::Unity6000_0.release().to_string(),
            DEFAULT_RELEASE
        );
        assert_eq!(MeasuredFamily::Unity6000_0.family_str(), DEFAULT_FAMILY);
        assert_eq!(
            MeasuredFamily::from_family(DEFAULT_FAMILY),
            Some(MeasuredFamily::Unity6000_0)
        );
    }

    #[test]
    fn other_families_are_other_versions() {
        for release in [
            "6000.1.0f1",
            "6000.3.0f1",
            "6000.6.3f1",
            "2022.3.71f1",
            "6001.0.0f1",
        ] {
            assert_eq!(family(release), None, "{release}");
        }
    }
}
