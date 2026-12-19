//! Hosting CoreCLR: the managed engine and the game's code run inside this process.
use anyhow::{Context, Result, bail};
use netcorehost::{hostfxr::Hostfxr, pdcstr, pdcstring::PdCString};
use serde::{Serialize, de::DeserializeOwned};
use std::path::{Path, PathBuf};

type CallFn = unsafe extern "system" fn(
    method: *const u8,
    method_length: i32,
    request: *const u8,
    request_length: i32,
    response: *mut *mut u8,
    response_length: *mut i32,
) -> i32;
type FreeFn = unsafe extern "system" fn(buffer: *mut u8);

/// A running CoreCLR with the managed engine loaded.
pub struct ManagedRuntime {
    call: Option<CallFn>,
    free: Option<FreeFn>,
    managed_dir: PathBuf,
    loader: netcorehost::hostfxr::DelegateLoader,
    // The context must outlive the function pointers.
    _context:
        netcorehost::hostfxr::HostfxrContext<netcorehost::hostfxr::InitializedForRuntimeConfig>,
}

// The function pointers are plain native entry points, callable from any thread.
unsafe impl Send for ManagedRuntime {}
unsafe impl Sync for ManagedRuntime {}

mod dotnet_install;
pub use dotnet_install::{
    DOTNET_EXE, DOTNET_MAJOR, DotnetNeed, bundled_runtime_candidates_for_exe, dotnet_has,
    find_dotnet,
};

/// The .NET installation that runs the managed engine: the first of `DOTNET_ROOT`, `~/.dotnet`,
/// the system locations and `PATH` with the .NET runtime the engine targets (one with other
/// versions only is skipped).
pub fn dotnet_root() -> Result<PathBuf> {
    find_dotnet(DotnetNeed::Runtime).map_err(anyhow::Error::msg)
}

/// The .NET installation that builds the managed engine: as [`dotnet_root`], with its SDK.
pub fn dotnet_sdk_root() -> Result<PathBuf> {
    find_dotnet(DotnetNeed::Sdk).map_err(anyhow::Error::msg)
}

/// `path` canonicalized without Windows' verbatim `\\?\` prefix, which can confuse `hostfxr`
/// and .NET path helpers when mixed with `/` separators.
fn canonical_host_path(path: &Path) -> std::io::Result<PathBuf> {
    let resolved = path.canonicalize()?;
    #[cfg(windows)]
    {
        let text = resolved.to_string_lossy();
        if let Some(unc) = text.strip_prefix(r"\\?\UNC\") {
            return Ok(PathBuf::from(format!(r"\\{unc}")));
        }
        if let Some(plain) = text.strip_prefix(r"\\?\")
            && plain.as_bytes().get(1) == Some(&b':')
        {
            return Ok(PathBuf::from(plain));
        }
    }
    Ok(resolved)
}

/// Where the managed engine was built: `UNBOUND_MANAGED_DIR`, `managed/` beside the executable or
/// one level up (a release archive's `bin/`), or the workspace's `target/managed`.
pub fn managed_dir() -> Result<PathBuf> {
    if let Some(dir) = std::env::var_os("UNBOUND_MANAGED_DIR") {
        return Ok(dir.into());
    }
    let mut candidates = Vec::new();
    // Through a symlink (an installation linked into ~/.local/bin), the real executable's
    // directory: macOS reports the path the program was started by.
    if let Ok(exe) = std::env::current_exe().and_then(|exe| canonical_host_path(&exe))
        && let Some(dir) = exe.parent()
    {
        candidates.push(dir.join("managed"));
        candidates.push(dir.join("../Resources/managed"));
        candidates.push(dir.join("../managed"));
    }
    // Cargo may keep test executables in a separate build directory.
    if let Some(target) = std::env::var_os("CARGO_TARGET_DIR") {
        candidates.push(PathBuf::from(target).join("managed"));
    }
    candidates.push(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../target/managed"));
    candidates
        .into_iter()
        .find(|dir| dir.join("Unbound.Host.dll").is_file())
        .context("the managed engine (Unbound.Host.dll) was not found; build with cargo build")
}

/// Where the slim standalone player managed host (`Unbound.PlayerHost.dll`) was built:
/// `UNBOUND_PLAYER_MANAGED_DIR`, `managed-player/` beside the executable or one level up, or
/// `<CARGO_TARGET_DIR>/managed-player`.
pub fn player_managed_dir() -> Result<PathBuf> {
    if let Some(dir) = std::env::var_os("UNBOUND_PLAYER_MANAGED_DIR") {
        return Ok(dir.into());
    }
    let mut candidates = Vec::new();
    if let Ok(exe) = std::env::current_exe().and_then(|exe| canonical_host_path(&exe))
        && let Some(dir) = exe.parent()
    {
        candidates.push(dir.join("managed-player"));
        candidates.push(dir.join("../Resources/managed-player"));
        candidates.push(dir.join("../managed-player"));
    }
    if let Some(target) = std::env::var_os("CARGO_TARGET_DIR") {
        candidates.push(PathBuf::from(target).join("managed-player"));
    }
    candidates.push(Path::new(env!("CARGO_MANIFEST_DIR")).join("../../target/managed-player"));
    candidates
        .into_iter()
        .find(|dir| dir.join("Unbound.PlayerHost.dll").is_file())
        .context(
            "the slim standalone managed host (Unbound.PlayerHost.dll) was not found; build with cargo build",
        )
}

/// Makes the calling thread able to run managed code that faults.
///
/// The runtime turns a null dereference in managed code into a `NullReferenceException` from its
/// SIGSEGV handler, which runs on the thread's alternate signal stack. Rust installs a small one
/// (8 KiB) on every thread it starts, and the runtime keeps an existing one, too small for its
/// handler: the process then dies of the first managed `NullReferenceException`. Removing Rust's
/// lets the runtime install its own when the thread first enters managed code. (This only loses
/// Rust's "stack overflow" message on this thread.)
///
/// [`ManagedRuntime::start`] does it for the thread that starts the runtime; any other thread
/// that calls managed code must call this first.
pub fn prepare_thread() {
    #[cfg(unix)]
    unsafe {
        // macOS requires `ss_size >= MINSIGSTKSZ` even when disabling the alternate stack,
        // otherwise `sigaltstack` fails with ENOMEM and leaves Rust's stack installed.
        let disable = libc::stack_t {
            ss_sp: std::ptr::null_mut(),
            ss_flags: libc::SS_DISABLE,
            ss_size: libc::MINSIGSTKSZ,
        };
        libc::sigaltstack(&disable, std::ptr::null_mut());
    }
}

fn ensure_thread_prepared() {
    thread_local! {
        static PREPARED: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
    }
    if !PREPARED.with(|prepared| prepared.replace(true)) {
        prepare_thread();
    }
}

fn latest_hostfxr(root: &Path) -> Result<PathBuf> {
    let fxr = root.join("host/fxr");
    let mut versions: Vec<(Vec<u32>, PathBuf)> = std::fs::read_dir(&fxr)?
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().to_string_lossy().to_string();
            let numbers = name
                .split(['.', '-'])
                .map_while(|p| p.parse().ok())
                .collect();
            Some((numbers, e.path()))
        })
        .collect();
    versions.sort();
    let dir = versions.pop().context("no hostfxr")?.1;
    let name = if cfg!(target_os = "macos") {
        "libhostfxr.dylib"
    } else if cfg!(windows) {
        "hostfxr.dll"
    } else {
        "libhostfxr.so"
    };
    Ok(dir.join(name))
}

impl ManagedRuntime {
    pub fn start() -> Result<Self> {
        // Edit and Continue (hot reload) needs the runtime to allow updates to loaded assemblies;
        // it is read once, when the runtime starts.
        if std::env::var_os("UNBOUND_NO_HOT_RELOAD").is_none() {
            // SAFETY: called before the runtime (or any other thread of ours) reads the environment.
            unsafe { std::env::set_var("DOTNET_MODIFIABLE_ASSEMBLIES", "debug") };
        }
        // Unbound has no Burst compiler: com.unity.burst runs as in an Editor started with Burst
        // compilation disabled, its code managed (BurstCompilerOptions and the Burst IL
        // post-processor read this variable; they run in this process).
        if std::env::var_os("UNITY_BURST_DISABLE_COMPILATION").is_none() {
            // SAFETY: as above, before the runtime starts.
            unsafe { std::env::set_var("UNITY_BURST_DISABLE_COMPILATION", "1") };
        }
        ensure_thread_prepared();
        let root = dotnet_root()?;
        let managed_dir = canonical_host_path(&managed_dir()?)?;
        let hostfxr = Hostfxr::load_from_path(latest_hostfxr(&root)?).context("loading hostfxr")?;
        let config = PdCString::from_os_str(managed_dir.join("Unbound.Host.runtimeconfig.json"))?;
        let dotnet_exe = PdCString::from_os_str(root.join(dotnet_install::DOTNET_EXE))?;
        let mut context = hostfxr
            .initialize_for_runtime_config_with_host_path(config, dotnet_exe)
            .context("initializing the .NET runtime")?;
        replace_framework_assemblies(&mut context, &managed_dir)?;
        let assembly = PdCString::from_os_str(managed_dir.join("Unbound.Host.dll"))?;
        context
            .load_assembly_from_path(&assembly)
            .context("loading Unbound.Host")?;
        let loader = context.get_delegate_loader()?;
        let call = loader
            .get_function_with_unmanaged_callers_only::<CallFn>(
                pdcstr!("Unbound.Host.Entry, Unbound.Host"),
                pdcstr!("Call"),
            )
            .context("Unbound.Host.Entry.Call")?;
        let free = loader
            .get_function_with_unmanaged_callers_only::<FreeFn>(
                pdcstr!("Unbound.Host.Entry, Unbound.Host"),
                pdcstr!("Free"),
            )
            .context("Unbound.Host.Entry.Free")?;
        Ok(Self {
            call: Some(*call),
            free: Some(*free),
            managed_dir,
            loader,
            _context: context,
        })
    }

    /// Starts CoreCLR for a self-contained standalone desktop player (`Unbound.PlayerHost.dll`)
    /// using an explicit bundled `dotnet_root` (when present) before falling back to [`dotnet_root`].
    pub fn start_standalone(
        bundled_dotnet_root: Option<&Path>,
        managed_dir: &Path,
        host_assembly: &str,
    ) -> Result<Self> {
        if std::env::var_os("UNITY_BURST_DISABLE_COMPILATION").is_none() {
            // SAFETY: called on startup before the runtime starts.
            unsafe { std::env::set_var("UNITY_BURST_DISABLE_COMPILATION", "1") };
        }
        ensure_thread_prepared();
        let root = if let Some(bundled) = bundled_dotnet_root
            && dotnet_has(bundled, DotnetNeed::Runtime)
        {
            canonical_host_path(bundled).unwrap_or_else(|_| bundled.to_path_buf())
        } else {
            dotnet_root()?
        };
        let managed_dir = canonical_host_path(managed_dir)?;
        let hostfxr_path = latest_hostfxr(&root)?;
        let hostfxr = Hostfxr::load_from_path(&hostfxr_path)
            .with_context(|| format!("loading hostfxr from {}", hostfxr_path.display()))?;
        let config_path = managed_dir.join(format!("{host_assembly}.runtimeconfig.json"));
        let config = PdCString::from_os_str(&config_path)?;
        let dotnet_root_pd = PdCString::from_os_str(&root)?;
        let mut context = hostfxr
            .initialize_for_runtime_config_with_dotnet_root(config, dotnet_root_pd)
            .with_context(|| {
                format!(
                    "initializing standalone .NET runtime (root={}, config={})",
                    root.display(),
                    config_path.display()
                )
            })?;
        replace_framework_assemblies(&mut context, &managed_dir)?;
        let assembly_path = managed_dir.join(format!("{host_assembly}.dll"));
        let assembly = PdCString::from_os_str(&assembly_path)?;
        context
            .load_assembly_from_path(&assembly)
            .with_context(|| format!("loading {}", assembly_path.display()))?;
        let loader = context.get_delegate_loader()?;
        Ok(Self {
            call: None,
            free: None,
            managed_dir,
            loader,
            _context: context,
        })
    }

    /// A native pointer to a static `[UnmanagedCallersOnly]` method of the managed engine.
    ///
    /// # Safety
    /// `F` must be an `extern "system"` function pointer type matching the method's signature.
    pub unsafe fn function<F: Copy>(&self, type_name: &str, method: &str) -> Result<F> {
        assert_eq!(std::mem::size_of::<F>(), std::mem::size_of::<*const ()>());
        let type_pd = PdCString::from_os_str(std::ffi::OsStr::new(type_name))?;
        let method_pd = PdCString::from_os_str(std::ffi::OsStr::new(method))?;
        let function = self
            .loader
            .get_function_with_unmanaged_callers_only::<unsafe extern "system" fn()>(
                &type_pd, &method_pd,
            )
            .with_context(|| format!("{type_name}::{method}"))?;
        let raw: unsafe extern "system" fn() = *function;
        Ok(unsafe { std::mem::transmute_copy(&raw) })
    }

    pub fn managed_dir(&self) -> &Path {
        &self.managed_dir
    }

    /// Calls a control method of the managed engine with a JSON request.
    pub fn call_raw(&self, method: &str, request: &[u8]) -> Result<Vec<u8>> {
        let call = self
            .call
            .context("control Call entry point is unavailable in standalone player host")?;
        let free = self
            .free
            .context("control Free entry point is unavailable in standalone player host")?;
        ensure_thread_prepared();
        let mut response: *mut u8 = std::ptr::null_mut();
        let mut length: i32 = 0;
        let status = unsafe {
            call(
                method.as_ptr(),
                method.len() as i32,
                request.as_ptr(),
                request.len() as i32,
                &mut response,
                &mut length,
            )
        };
        let bytes = unsafe { std::slice::from_raw_parts(response, length as usize) }.to_vec();
        unsafe { free(response) };
        if status != 0 {
            bail!(
                "managed `{method}` failed: {}",
                String::from_utf8_lossy(&bytes)
            );
        }
        Ok(bytes)
    }

    pub fn call<Req: Serialize, Resp: DeserializeOwned>(
        &self,
        method: &str,
        request: &Req,
    ) -> Result<Resp> {
        let request = serde_json::to_vec(request)?;
        let response = self.call_raw(method, &request)?;
        serde_json::from_slice(&response)
            .with_context(|| format!("decoding the response of `{method}`"))
    }
}

/// Class library assemblies whose shared-framework build is a stub Unbound replaces with the full
/// one it ships: BinaryFormatter (Unity's Mono has it; .NET's in-box assembly only throws).
const REPLACED_FRAMEWORK_ASSEMBLIES: &[&str] = &["System.Runtime.Serialization.Formatters"];

/// Points the trusted platform assemblies at Unbound's copies of [`REPLACED_FRAMEWORK_ASSEMBLIES`].
/// The host would pick between the framework's and the app's by version, and a newer runtime patch
/// would silently win; every reference (forwarded through `mscorlib`/`netstandard` too) has to bind
/// to the same full assembly.
fn replace_framework_assemblies(
    context: &mut netcorehost::hostfxr::HostfxrContext<
        netcorehost::hostfxr::InitializedForRuntimeConfig,
    >,
    managed_dir: &Path,
) -> Result<()> {
    let key = pdcstr!("TRUSTED_PLATFORM_ASSEMBLIES");
    let tpa = context
        .get_runtime_property_value(key)
        .context("reading the trusted platform assemblies")?
        .to_string_lossy();
    let separator = if cfg!(windows) { ';' } else { ':' };
    let mut paths: Vec<String> = tpa
        .split(separator)
        .filter(|p| !p.is_empty())
        .map(str::to_owned)
        .collect();
    for name in REPLACED_FRAMEWORK_ASSEMBLIES {
        let ours = managed_dir.join(format!("{name}.dll"));
        if !ours.is_file() {
            bail!("{} is missing (the managed build ships it)", ours.display());
        }
        paths.retain(|p| Path::new(p).file_stem().and_then(|s| s.to_str()) != Some(name));
        paths.push(ours.to_string_lossy().into_owned());
    }
    let value = PdCString::from_os_str(std::ffi::OsStr::new(&paths.join(&separator.to_string())))?;
    context
        .set_runtime_property_value(key, value)
        .context("setting the trusted platform assemblies")?;
    Ok(())
}
