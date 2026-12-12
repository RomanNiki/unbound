//! Populates the local cache with a Unity release's canonical Linux Editor API reference
//! (`Managed/UnityEngine` + `AndroidPlayer`, `LinuxStandaloneSupport`, `iOSSupport` modules) so
//! build-time stub generation can run on machines without Unity Hub (such as CI runners).
use anyhow::Result;
use std::path::Path;
use unbound_compat::{MeasuredFamily, UnityVersion};
use unbound_project::{UnityInstall, editor_archive, install};

fn resolve_release(arg: &str) -> Result<UnityVersion> {
    if let Some(family) = MeasuredFamily::from_family(arg) {
        return Ok(family.release());
    }
    arg.parse::<UnityVersion>()
        .map_err(|e| anyhow::anyhow!("invalid Unity release or family '{arg}': {e}"))
}

fn main() -> Result<()> {
    let arg = std::env::args()
        .nth(1)
        .unwrap_or_else(|| unbound_compat::DEFAULT_FAMILY.to_string());
    let release = resolve_release(&arg)?;

    if let Ok(explicit) = std::env::var("UNBOUND_UNITY")
        && !explicit.is_empty()
    {
        let install = UnityInstall::at(Path::new(&explicit), release)?;
        if install::has_api_reference_platforms(&install.data) {
            println!("{}", install.data.display());
            return Ok(());
        }
        let reference = install.api_reference()?;
        println!(
            "{}",
            reference
                .managed_engine_dir
                .parent()
                .and_then(Path::parent)
                .unwrap_or(&reference.managed_engine_dir)
                .display()
        );
        return Ok(());
    }

    if cfg!(target_os = "linux")
        && let Some(data) = install::installed_data(&release.to_string())
        && install::has_api_reference_platforms(&data)
    {
        println!("{}", data.display());
        return Ok(());
    }

    let data = editor_archive::fetch_api_reference(release)?;
    println!("{}", data.display());
    Ok(())
}
