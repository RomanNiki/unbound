//! Builds the managed engine (`managed/`) and the native library it calls (`native/`: PhysX with
//! Unbound's shim) into `target/managed` whenever their sources change, so that `cargo build` alone
//! produces a runnable tool.
use std::{
    path::{Path, PathBuf},
    process::Command,
    time::Instant,
};

#[path = "build/native_cache.rs"]
mod native_cache;

fn main() {
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let root = manifest.parent().unwrap().parent().unwrap();
    let managed = root.join("managed");
    println!("cargo:rerun-if-changed={}", managed.display());
    println!(
        "cargo:rerun-if-changed={}",
        root.join("data/profiles").display()
    );
    let target = std::env::var_os("CARGO_TARGET_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| root.join("target"));
    println!("cargo:rerun-if-env-changed=UNBOUND_BUILD_TIMINGS");
    println!("cargo:rerun-if-env-changed=UNBOUND_NATIVE_CACHE");
    let started = Instant::now();
    let reused = build_physx(root, &target.join("managed"));
    phase(
        "native-total",
        started,
        if reused { "hit" } else { "built" },
    );
    copy_physx_to_player(&target);
    println!("cargo:rerun-if-env-changed=UNBOUND_SKIP_MANAGED_BUILD");
    println!("cargo:rerun-if-env-changed=UNBOUND_UNITY");
    println!("cargo:rerun-if-env-changed=UNBOUND_CACHE");
    println!("cargo:rerun-if-env-changed=UNBOUND_CACHE_DIR");
    println!("cargo:rerun-if-env-changed=XDG_CACHE_HOME");
    println!("cargo:rerun-if-env-changed=LOCALAPPDATA");
    println!("cargo:rerun-if-env-changed=UNBOUND_REQUIRE_API_REFERENCE");
    if std::env::var_os("UNBOUND_SKIP_MANAGED_BUILD").is_some() {
        return;
    }
    let dotnet = dotnet_executable();
    if build(&dotnet, &target, &managed) && build_player_host(&dotnet, &target, &managed) {
        return;
    }
    panic!("building the managed engine failed");
}

fn copy_physx_to_player(target: &Path) {
    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let name = match target_os.as_str() {
        "windows" => "unbound_physx.dll",
        "macos" | "ios" => "libunbound_physx.dylib",
        _ => "libunbound_physx.so",
    };
    let src = target.join("managed").join(name);
    if !src.is_file() {
        return;
    }
    let player_dir = target.join("managed-player");
    let _ = std::fs::create_dir_all(&player_dir);
    let dst = player_dir.join(name);
    let needs_copy = match (std::fs::metadata(&src), std::fs::metadata(&dst)) {
        (Ok(sm), Ok(dm)) => sm.len() != dm.len() || sm.modified().ok() != dm.modified().ok(),
        _ => true,
    };
    if needs_copy {
        let _ = std::fs::copy(&src, &dst);
    }
}

fn build_player_host(dotnet: &PathBuf, target: &Path, managed: &Path) -> bool {
    let started = Instant::now();
    let mut command = Command::new(dotnet);
    command.env_remove("Platform");
    command.args([
        "build",
        "-c",
        "Release",
        "-v",
        "q",
        "-nologo",
        "-clp:ErrorsOnly",
        "-o",
    ]);
    command.arg(target.join("managed-player"));
    let success = command
        .arg(managed.join("Unbound.PlayerHost/Unbound.PlayerHost.csproj"))
        .status()
        .unwrap_or_else(|e| panic!("running {}: {e}", dotnet.display()))
        .success();
    phase(
        "managed-player",
        started,
        if success { "ok" } else { "failed" },
    );
    success
}

fn build(dotnet: &PathBuf, target: &Path, managed: &Path) -> bool {
    let started = Instant::now();
    let mut command = Command::new(dotnet);
    // Visual Studio's vcvarsall.bat sets Platform=x64, which redirects MSBuild's OutputPath under
    // x64/ and breaks the AnyCPU managed output layout expected by Unbound.StubGen and packaging.
    command.env_remove("Platform");
    command.args([
        "build",
        "-c",
        "Release",
        "-v",
        "q",
        "-nologo",
        "-clp:ErrorsOnly",
        "-o",
    ]);
    command.arg(target.join("managed"));
    let success = command
        .arg(managed.join("Unbound.Host/Unbound.Host.csproj"))
        .status()
        .unwrap_or_else(|e| panic!("running {}: {e}", dotnet.display()))
        .success();
    phase("managed", started, if success { "ok" } else { "failed" });
    success
}

fn phase(name: &str, started: Instant, result: &str) {
    if std::env::var_os("UNBOUND_BUILD_TIMINGS").is_some() {
        eprintln!(
            "unbound-build: phase={name} seconds={:.6} result={result}",
            started.elapsed().as_secs_f64()
        );
    }
}

/// Every directory under `dir` (itself included), for PhysX's flat include paths.
fn directories(dir: &Path, into: &mut Vec<PathBuf>) {
    into.push(dir.to_path_buf());
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir)
        .unwrap_or_else(|e| panic!("reading {}: {e}", dir.display()))
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .filter(|path| path.is_dir())
        .collect();
    entries.sort();
    for entry in entries {
        directories(&entry, into);
    }
}

fn sources(dir: &Path, extension: &str, into: &mut Vec<PathBuf>) {
    let mut entries: Vec<PathBuf> = std::fs::read_dir(dir)
        .unwrap_or_else(|e| panic!("reading {}: {e}", dir.display()))
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .collect();
    entries.sort();
    for entry in entries {
        if entry.is_dir() {
            sources(&entry, extension, into);
        } else if entry.extension().is_some_and(|ext| ext == extension) {
            into.push(entry);
        }
    }
}

/// Compiles PhysX 4.1 and NvCloth 1.1 (`native/physx`, `native/nvcloth`: the releases Unity runs)
/// into static archives and links them with the flat C shims (`native/unbound_physx.cpp`,
/// `native/unbound_cloth.cpp`) into the `unbound_physx` library next to the managed engine, with
/// libtess2 (`native/libtess2`) and its shim for UI Toolkit's Painter2D fills
/// (`native/unbound_tess.c`), and Mbed TLS (`native/mbedtls`) with the Unity TLS binding's shim
/// (`native/unbound_tls.c`).
fn build_physx(root: &Path, out_dir: &Path) -> bool {
    let native = root.join("native");
    let physx = native.join("physx");
    let nvcloth = native.join("nvcloth");
    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let out = PathBuf::from(std::env::var("OUT_DIR").unwrap());

    // PhysX: every source directory is an include directory, as its CMake has them.
    let mut physx_includes = Vec::new();
    directories(&physx.join("source"), &mut physx_includes);
    physx_includes.push(physx.join("include"));
    physx_includes.push(physx.join("pxshared/include"));
    let physx_defines: &[(&str, Option<&str>)] = &[
        ("NDEBUG", None),
        ("PX_SUPPORT_PVD", Some("0")),
        ("PX_PHYSX_STATIC_LIB", None),
        ("DISABLE_CUDA_PHYSX", None),
        ("PX_NVTX", Some("0")),
        ("PX_COOKING", None),
    ];
    let mut physx_sources = Vec::new();
    sources(&physx.join("source"), "cpp", &mut physx_sources);
    // Platform layers (foundation, device): `windows/` on Windows, `unix/` and `linux/` elsewhere.
    physx_sources.retain(|path| {
        let source = path.strip_prefix(&physx).unwrap_or(path);
        let has = |name: &str| source.components().any(|c| c.as_os_str() == name);
        if target_os == "windows" {
            !has("unix") && !has("linux")
        } else {
            !has("windows")
        }
    });
    let mut physx_headers = Vec::new();
    for dir in ["source", "include", "pxshared"] {
        sources(&physx.join(dir), "h", &mut physx_headers);
    }
    let physx_archive = archive(
        &out,
        "physx",
        &physx_sources,
        &physx_headers,
        &physx_includes,
        physx_defines,
        &[],
    );

    // NvCloth: the CPU solver (SSE2 on x86, scalar elsewhere; no CUDA or DirectX) and the cooking
    // extensions, on PhysX's PxShared. Its NEON solver is Android's (cpu-features), so on ARM the
    // compiler's NEON macros are taken away and NvSimd falls back to scalar.
    let nvcloth_includes = vec![
        nvcloth.join("include"),
        nvcloth.join("extensions/include"),
        nvcloth.join("src"),
        nvcloth.join("extensions/src"),
        physx.join("pxshared/include"),
    ];
    let mut nvcloth_defines: Vec<(&str, Option<&str>)> = vec![
        ("NDEBUG", None),
        ("NV_CLOTH_ENABLE_CUDA", Some("0")),
        ("NV_CLOTH_ENABLE_DX11", Some("0")),
    ];
    if target_os == "windows" {
        // Linked statically into the shim library: no dllimport on its declarations.
        nvcloth_defines.push(("NV_CLOTH_IMPORT", Some("")));
        // The SSE2 constraint solver of the other platforms, not MSVC's AVX/FMA dispatch: the same
        // results on every OS.
        nvcloth_defines.push(("NV_AVX", Some("0")));
    }
    let nvcloth_defines = nvcloth_defines.as_slice();
    let mut nvcloth_sources = Vec::new();
    for dir in ["src", "extensions/src"] {
        for entry in
            std::fs::read_dir(nvcloth.join(dir)).unwrap_or_else(|e| panic!("reading {dir}: {e}"))
        {
            let path = entry.unwrap().path();
            if path.extension().is_some_and(|e| e == "cpp") {
                nvcloth_sources.push(path);
            }
        }
    }
    nvcloth_sources.push(nvcloth.join("include/NvCloth/ps/PsAllocator.cpp"));
    nvcloth_sources.push(nvcloth.join(if target_os == "windows" {
        "src/ps/windows/PsWindowsAtomic.cpp"
    } else {
        "src/ps/unix/PsUnixAtomic.cpp"
    }));
    nvcloth_sources.sort();
    let mut nvcloth_headers = Vec::new();
    sources(&nvcloth, "h", &mut nvcloth_headers);
    let target_arch = std::env::var("CARGO_CFG_TARGET_ARCH").unwrap_or_default();
    let nvcloth_flags: &[&str] = if matches!(target_arch.as_str(), "aarch64" | "arm") {
        &["-U__ARM_NEON", "-U__ARM_NEON__"]
    } else {
        &[]
    };
    let nvcloth_archive = archive(
        &out,
        "nvcloth",
        &nvcloth_sources,
        &nvcloth_headers,
        &nvcloth_includes,
        nvcloth_defines,
        nvcloth_flags,
    );

    // Mbed TLS 3.6 (native/mbedtls/source.py: a pinned release), the library the Unity TLS binding
    // is a layer over, with its shim (native/unbound_tls.c, the binding's unitytls_ functions).
    let mbedtls = prepare_mbedtls(&native);
    let mbedtls_includes = vec![mbedtls.join("include"), mbedtls.join("library")];
    let mut mbedtls_sources = Vec::new();
    sources(&mbedtls.join("library"), "c", &mut mbedtls_sources);
    let mut mbedtls_headers = Vec::new();
    sources(&mbedtls.join("include"), "h", &mut mbedtls_headers);
    sources(&mbedtls.join("library"), "h", &mut mbedtls_headers);
    let mbedtls_archive = archive_language(
        &out,
        "mbedtls",
        &mbedtls_sources,
        &mbedtls_headers,
        &mbedtls_includes,
        &[],
        &[],
        false,
    );
    let mut tls_build = cc::Build::new();
    configure_language(&mut tls_build, &mbedtls_includes, &[], &[], false);
    let tls_compiler = tls_build.get_compiler();

    println!("cargo:rerun-if-changed={}", native.display());
    let mut build = cc::Build::new();
    configure(&mut build, &physx_includes, physx_defines, &[]);
    let compiler = build.get_compiler();
    let mut cloth_build = cc::Build::new();
    configure(
        &mut cloth_build,
        &nvcloth_includes,
        nvcloth_defines,
        nvcloth_flags,
    );
    let cloth_compiler = cloth_build.get_compiler();
    // libtess2 is C, compiled without floating-point contraction (every product rounded) so fills
    // match tests/projects/uitkpainter; only the shim's ua_tess_ functions are exported.
    let tess = native.join("libtess2");
    let mut tess_sources = Vec::new();
    sources(&tess.join("Source"), "c", &mut tess_sources);
    tess_sources.sort();
    tess_sources.push(native.join("unbound_tess.c"));
    let mut tess_build = cc::Build::new();
    tess_build
        .includes([tess.join("Include"), tess.join("Source")])
        .define("NDEBUG", None)
        .opt_level(2)
        .debug(false)
        .pic(true)
        .warnings(false)
        .cargo_metadata(true);
    if !tess_build.get_compiler().is_like_msvc() {
        tess_build
            .flag("-ffp-contract=off")
            .flag("-fvisibility=hidden");
    }
    let tess_compiler = tess_build.get_compiler();
    let mut link_sources = vec![
        (&compiler, native.join("unbound_physx.cpp")),
        (&cloth_compiler, native.join("unbound_cloth.cpp")),
        (&tls_compiler, native.join("unbound_tls.c")),
    ];
    link_sources.extend(
        tess_sources
            .iter()
            .map(|file| (&tess_compiler, file.clone())),
    );
    let link_inputs: Vec<(&cc::Tool, &Path)> = link_sources
        .iter()
        .map(|(tool, file)| (*tool, file.as_path()))
        .collect();
    let name = match target_os.as_str() {
        "windows" => "unbound_physx.dll",
        "macos" | "ios" => "libunbound_physx.dylib",
        _ => "libunbound_physx.so",
    };
    let library = out_dir.join(name);
    // Cargo also reruns the script when this output is removed or modified.
    println!("cargo:rerun-if-changed={}", library.display());
    let receipt = out.join("native-link-v1.receipt");
    let started = Instant::now();
    let key = if std::env::var("UNBOUND_NATIVE_CACHE").as_deref() == Ok("0") {
        None
    } else {
        native_cache::key(
            &link_inputs,
            &[&physx_archive, &nvcloth_archive, &mbedtls_archive],
            &library,
        )
        .unwrap_or_else(|error| panic!("fingerprinting native link inputs: {error}"))
    };
    let reused = key
        .as_ref()
        .is_some_and(|key| native_cache::valid(&receipt, key, &library));
    phase(
        "native-key",
        started,
        if reused {
            "hit"
        } else if key.is_some() {
            "miss"
        } else {
            "disabled"
        },
    );
    if reused {
        return true;
    }
    // A failed forced rebuild must not leave an old success receipt usable.
    match std::fs::remove_file(&receipt) {
        Ok(()) => (),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => (),
        Err(error) => panic!("removing {}: {error}", receipt.display()),
    }
    let started = Instant::now();
    let mut objects = build
        .file(native.join("unbound_physx.cpp"))
        .compile_intermediates();
    objects.extend(
        cloth_build
            .file(native.join("unbound_cloth.cpp"))
            .compile_intermediates(),
    );
    objects.extend(tess_build.files(&tess_sources).compile_intermediates());
    objects.extend(
        tls_build
            .file(native.join("unbound_tls.c"))
            .compile_intermediates(),
    );
    phase("shim-compile", started, "built");

    std::fs::create_dir_all(out_dir)
        .unwrap_or_else(|e| panic!("creating {}: {e}", out_dir.display()));
    let mut link = compiler.to_command();
    if compiler.is_like_msvc() {
        link.arg("/LD")
            .args(&objects)
            .arg(&physx_archive)
            .arg(&nvcloth_archive)
            .arg(&mbedtls_archive)
            // PhysX's foundation sockets, the TLS shim's system roots and entropy.
            .args([
                "ws2_32.lib",
                "crypt32.lib",
                "advapi32.lib",
                "bcrypt.lib",
                "user32.lib",
            ])
            .arg(format!("/Fe{}", library.display()))
            // The import library and export file beside the objects, not in the output directory.
            .arg("/link")
            .arg(format!(
                "/IMPLIB:{}",
                out.join("unbound_physx.lib").display()
            ));
    } else {
        link.arg(if target_os == "macos" {
            "-dynamiclib"
        } else {
            "-shared"
        })
        .arg("-o")
        .arg(&library)
        .args(&objects)
        .arg(&physx_archive)
        .arg(&nvcloth_archive)
        .arg(&mbedtls_archive);
        if target_os != "macos" {
            link.args(["-lpthread", "-ldl", "-lm"]);
        } else {
            // Use a relocatable @rpath install name (not the build-runner absolute output path),
            // and link Apple frameworks for the TLS shim's keychain trusted roots.
            link.args([
                "-install_name",
                "@rpath/libunbound_physx.dylib",
                "-framework",
                "Security",
                "-framework",
                "CoreFoundation",
            ]);
        }
    }
    let started = Instant::now();
    let status = link
        .status()
        .unwrap_or_else(|e| panic!("linking {}: {e}", library.display()));
    assert!(status.success(), "linking {} failed", library.display());
    phase("native-link", started, "built");
    if let Some(key) = key {
        let after = native_cache::key(
            &link_inputs,
            &[&physx_archive, &nvcloth_archive, &mbedtls_archive],
            &library,
        )
        .unwrap_or_else(|error| panic!("rechecking native link inputs: {error}"));
        assert_eq!(
            Some(key),
            after,
            "native inputs changed during the build; rebuild before using this runtime"
        );
        native_cache::record(&receipt, &key, &library)
            .unwrap_or_else(|error| panic!("recording native link result: {error}"));
    }
    false
}

/// The prepared Mbed TLS tree of native/mbedtls/source.py (fetched once into Unbound's
/// dependency cache, checked against its SHA-256).
fn prepare_mbedtls(native: &Path) -> PathBuf {
    let prepare = native.join("mbedtls/source.py");
    println!("cargo:rerun-if-changed={}", prepare.display());
    println!(
        "cargo:rerun-if-changed={}",
        native.join("pinned_source.py").display()
    );
    for key in [
        "XDG_CACHE_HOME",
        "UNBOUND_MBEDTLS_ARCHIVE",
        "UNBOUND_OFFLINE",
        "CARGO_NET_OFFLINE",
    ] {
        println!("cargo:rerun-if-env-changed={key}");
    }
    let output = std::process::Command::new(python())
        .arg(&prepare)
        .output()
        .expect("running the Mbed TLS dependency preparation");
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    PathBuf::from(String::from_utf8(output.stdout).unwrap().trim())
}

/// The Python 3 interpreter for the dependency preparations: `PYTHON` when set, else `python3`
/// (`python` on Windows, where `python3` is often only the Microsoft Store launcher stub).
fn python() -> std::ffi::OsString {
    println!("cargo:rerun-if-env-changed=PYTHON");
    std::env::var_os("PYTHON")
        .unwrap_or_else(|| if cfg!(windows) { "python" } else { "python3" }.into())
}

/// The C++ settings of the native code: as PhysX's CMake for Linux, plus no fused multiply-add
/// (determinism) and only the shims' functions exported.
fn configure(
    build: &mut cc::Build,
    includes: &[PathBuf],
    defines: &[(&str, Option<&str>)],
    flags: &[&str],
) {
    configure_language(build, includes, defines, flags, true);
}

/// [`configure`] for C++ or C sources (C: C99, without the C++-only flags).
fn configure_language(
    build: &mut cc::Build,
    includes: &[PathBuf],
    defines: &[(&str, Option<&str>)],
    flags: &[&str],
    cpp: bool,
) {
    build
        .cpp(cpp)
        .includes(includes)
        .opt_level(2)
        .debug(false)
        .pic(true)
        .warnings(false)
        // get_compiler below emits cc-rs' complete compiler-environment watches.
        // Only link metadata must stay off: we link the SDKs into a separate .so.
        .cargo_metadata(true);
    for (name, value) in defines {
        build.define(name, *value);
    }
    if build.get_compiler().is_like_msvc() {
        build.flag(if cpp { "/std:c++14" } else { "/std:c11" });
    } else if cpp {
        build
            .flag("-std=c++14")
            .flag("-fno-rtti")
            .flag("-fno-exceptions")
            .flag("-fno-strict-aliasing")
            .flag("-ffp-contract=off")
            .flag("-fvisibility=hidden");
    } else {
        build
            .flag("-std=c99")
            .flag("-fno-strict-aliasing")
            .flag("-fvisibility=hidden");
    }
    for flag in flags {
        build.flag(flag);
    }
    build.cargo_metadata(false);
}

/// A static archive keyed by source/header contents, compiler inputs and a format version.
fn archive(
    out: &Path,
    name: &str,
    files: &[PathBuf],
    headers: &[PathBuf],
    includes: &[PathBuf],
    defines: &[(&str, Option<&str>)],
    flags: &[&str],
) -> PathBuf {
    archive_language(out, name, files, headers, includes, defines, flags, true)
}

/// [`archive`] of C++ or C sources.
#[allow(clippy::too_many_arguments)]
fn archive_language(
    out: &Path,
    name: &str,
    files: &[PathBuf],
    headers: &[PathBuf],
    includes: &[PathBuf],
    defines: &[(&str, Option<&str>)],
    flags: &[&str],
    cpp: bool,
) -> PathBuf {
    let started = Instant::now();
    let mut build = cc::Build::new();
    configure_language(&mut build, includes, defines, flags, cpp);
    let compiler = build.get_compiler();
    let mut fingerprint = blake3::Hasher::new();
    fingerprint.update(b"unbound-sdk-archive-v2\0");
    for name in ["TARGET", "HOST"] {
        fingerprint.update(name.as_bytes());
        fingerprint.update(std::env::var(name).unwrap_or_default().as_bytes());
        fingerprint.update(&[0]);
    }
    for argument in std::iter::once(compiler.path().as_os_str())
        .chain(compiler.args().iter().map(|arg| arg.as_os_str()))
    {
        let bytes = argument.as_encoded_bytes();
        fingerprint.update(&(bytes.len() as u64).to_le_bytes());
        fingerprint.update(bytes);
    }
    if let Ok(bytes) = std::fs::read(compiler.path()) {
        fingerprint.update(blake3::hash(&bytes).as_bytes());
    }
    for file in files.iter().chain(headers.iter()) {
        let path = file.as_os_str().as_encoded_bytes();
        let bytes = std::fs::read(file)
            .unwrap_or_else(|error| panic!("reading {}: {error}", file.display()));
        fingerprint.update(&(path.len() as u64).to_le_bytes());
        fingerprint.update(path);
        fingerprint.update(&(bytes.len() as u64).to_le_bytes());
        fingerprint.update(&bytes);
    }
    let archive_dir = out.join(format!("{name}-{}", fingerprint.finalize().to_hex()));
    let lib = format!("unbound_{name}_sdk");
    let archive = archive_dir.join(if compiler.is_like_msvc() {
        format!("{lib}.lib")
    } else {
        format!("lib{lib}.a")
    });
    let reused = archive.exists();
    if !reused {
        build.files(files).out_dir(&archive_dir).compile(&lib);
    }
    phase(name, started, if reused { "hit" } else { "built" });
    archive
}

mod dotnet_install {
    include!("src/dotnet_install.rs");
}

/// The `dotnet` of the first installation with a .NET SDK the managed engine builds with (the
/// runtime host picks its installation by the same rule, src/dotnet_install.rs).
fn dotnet_executable() -> PathBuf {
    println!("cargo:rerun-if-env-changed=DOTNET_ROOT");
    match dotnet_install::find_dotnet(dotnet_install::DotnetNeed::Sdk) {
        Ok(root) => {
            // PATH decides only when the installation came from it.
            if dotnet_install::found_on_path(&root) {
                println!("cargo:rerun-if-env-changed=PATH");
            }
            root.join(dotnet_install::DOTNET_EXE)
        }
        Err(message) => panic!("{message}"),
    }
}
