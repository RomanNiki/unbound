//! Compiles libvorbis and libogg (`native/vorbis`) into the crate: FSB5 Vorbis clips need their
//! setup headers made again by libvorbis' encoder (see `src/fsb5.rs`), through
//! `native/unbound_vorbis.c`. Also libtess2 (`native/libtess2`), which triangulates Tight sprite
//! meshes as the Editor does (see `src/sprite_mesh.rs`), and the GLU polygon tessellator for
//! model n-gons (`native/glu_tess`, `src/model/triangulation.rs`).
#[cfg(not(feature = "full"))]
fn main() {}

#[cfg(feature = "full")]
fn main() {
    full_build::run();
}

#[cfg(feature = "full")]
mod full_build {
    use std::path::{Path, PathBuf};

    pub fn run() {
        let native = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native");
        build_crunch(&native);
        build_libxmp_lite(&native);
        let astc = native.join("astcenc");
        let astc_adapter = native.join("unbound_astc.cpp");
        println!("cargo:rerun-if-changed={}", astc.display());
        println!("cargo:rerun-if-changed={}", astc_adapter.display());
        let mut astc_sources: Vec<_> = std::fs::read_dir(&astc)
            .expect("reading native/astcenc")
            .map(|e| e.unwrap().path())
            .filter(|p| p.extension().is_some_and(|e| e == "cpp"))
            .collect();
        astc_sources.sort();
        let arch = std::env::var("CARGO_CFG_TARGET_ARCH").unwrap();
        cc::Build::new()
            .cpp(true)
            .std("c++14")
            .files(astc_sources)
            .file(astc_adapter)
            .include(&native)
            .define("ASTCENC_DYNAMIC_LIBRARY", None)
            .define("ASTCENC_SSE", if arch == "x86_64" { "20" } else { "0" })
            .define("ASTCENC_NEON", if arch == "aarch64" { "1" } else { "0" })
            .define("ASTCENC_AVX", "0")
            .define("ASTCENC_F16C", "0")
            .define("ASTCENC_POPCNT", "0")
            .define("NDEBUG", None)
            .opt_level(2)
            .flag_if_supported("-ffp-contract=off")
            .warnings(false)
            .compile("unbound_astc");
        if arch == "x86_64" {
            let avx2_adapter = native.join("unbound_astc_avx2.cpp");
            println!("cargo:rerun-if-changed={}", avx2_adapter.display());
            let mut avx2 = cc::Build::new();
            avx2.cpp(true)
                .std("c++14")
                .file(avx2_adapter)
                .include(&native)
                .define("ASTCENC_SSE", "41")
                .define("ASTCENC_NEON", "0")
                .define("ASTCENC_AVX", "2")
                .define("ASTCENC_F16C", "1")
                .define("ASTCENC_POPCNT", "1")
                .define("NDEBUG", None)
                .opt_level(2)
                .warnings(false);
            if avx2.get_compiler().is_like_msvc() {
                avx2.flag("/arch:AVX2").flag("/fp:precise");
            } else {
                avx2.flag("-mavx2")
                    .flag("-msse4.1")
                    .flag("-mpopcnt")
                    .flag("-mf16c")
                    .flag_if_supported("-ffp-contract=off");
            }
            avx2.compile("unbound_astc_avx2");
        }
        println!(
            "cargo:rerun-if-changed={}",
            native.join("amd_bc4").display()
        );
        println!("cargo:rerun-if-changed={}", native.join("bc7e").display());
        println!(
            "cargo:rerun-if-changed={}",
            native.join("stb_dxt").display()
        );
        println!(
            "cargo:rerun-if-changed={}",
            native.join("unbound_runtime_dxt.cpp").display()
        );
        println!(
            "cargo:rerun-if-changed={}",
            native.join("unbound_bc7e.cpp").display()
        );
        cc::Build::new()
            .cpp(true)
            .std("c++17")
            .file(native.join("bc7e/basisu_bc7e_scalar.cpp"))
            .file(native.join("unbound_bc7e.cpp"))
            .file(native.join("amd_bc4/encode.cpp"))
            .file(native.join("unbound_runtime_dxt.cpp"))
            .define("NDEBUG", None)
            .opt_level(2)
            .flag_if_supported("-ffp-contract=off")
            .warnings(false)
            .compile("unbound_bc7e");
        let tess = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/libtess2");
        println!("cargo:rerun-if-changed={}", tess.display());
        let mut tess_sources: Vec<PathBuf> = std::fs::read_dir(tess.join("Source"))
            .expect("reading native/libtess2/Source")
            .map(|e| e.unwrap().path())
            .filter(|p| p.extension().is_some_and(|e| e == "c"))
            .collect();
        tess_sources.sort();
        // The Editor's libtess2 has no fused multiply-adds: keep every product rounded.
        cc::Build::new()
            .files(&tess_sources)
            .include(tess.join("Include"))
            .define("NDEBUG", None)
            .opt_level(2)
            .flag_if_supported("-ffp-contract=off")
            .warnings(false)
            .compile("unbound_tess2");
        let glu = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../native/glu_tess");
        let adapter = glu.join("../unbound_model_tess.c");
        println!("cargo:rerun-if-changed={}", glu.display());
        println!("cargo:rerun-if-changed={}", adapter.display());
        let mut sources: Vec<_> = std::fs::read_dir(glu.join("Source"))
            .unwrap()
            .map(|e| e.unwrap().path())
            // This implementation file is included by priorityq.c.
            .filter(|p| {
                p.extension().is_some_and(|e| e == "c")
                    && p.file_name().unwrap() != "priorityq-heap.c"
            })
            .collect();
        sources.sort();
        cc::Build::new()
            .files(sources)
            .file(adapter)
            .include(glu.join("Include"))
            .define("NDEBUG", None)
            .opt_level(2)
            .flag_if_supported("-ffp-contract=off")
            .warnings(false)
            .compile("unbound_model_tess");
        // intel_tex_2's ISPC kernels come with C++ glue (exception personality): the platform's C++
        // runtime, libc++ on Apple systems. MSVC links its C++ runtime by itself.
        if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() != Ok("msvc") {
            let cxx = match std::env::var("CARGO_CFG_TARGET_VENDOR").as_deref() {
                Ok("apple") => "c++",
                _ => "stdc++",
            };
            println!("cargo:rustc-link-lib=dylib={cxx}");
        }
    }

    /// The Python 3 interpreter for the dependency preparations: `PYTHON` when set, else `python3`
    /// (`python` on Windows, where `python3` is often only the Microsoft Store launcher stub).
    fn python() -> std::ffi::OsString {
        println!("cargo:rerun-if-env-changed=PYTHON");
        std::env::var_os("PYTHON")
            .unwrap_or_else(|| if cfg!(windows) { "python" } else { "python3" }.into())
    }

    fn build_crunch(native: &Path) {
        let prepare = native.join("crunch/source.py");
        let adapter = native.join("unbound_crunch.cpp");
        let threading = native.join("unbound_crunch_threading.h");
        println!("cargo:rerun-if-changed={}", prepare.display());
        println!(
            "cargo:rerun-if-changed={}",
            native.join("pinned_source.py").display()
        );
        println!("cargo:rerun-if-changed={}", adapter.display());
        println!("cargo:rerun-if-changed={}", threading.display());
        for key in [
            "XDG_CACHE_HOME",
            "UNBOUND_CRUNCH_ARCHIVE",
            "UNBOUND_OFFLINE",
            "CARGO_NET_OFFLINE",
        ] {
            println!("cargo:rerun-if-env-changed={key}");
        }
        let output = std::process::Command::new(python())
            .arg(&prepare)
            .output()
            .expect("running the Crunch dependency preparation");
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let root = PathBuf::from(String::from_utf8(output.stdout).unwrap().trim());
        let source = root.join("crnlib");
        println!("cargo:rerun-if-changed={}", root.display());
        // Use the library's source list, without the command-line program or stale build entries.
        let makefile = std::fs::read_to_string(source.join("Makefile")).unwrap();
        let objects = makefile
            .split("OBJECTS =")
            .nth(1)
            .unwrap()
            .split("\n\n")
            .next()
            .unwrap();
        let mut build = cc::Build::new();
        build.cpp(true).std("c++14");
        let msvc = build.get_compiler().is_like_msvc();
        // On Windows, LZMA's Types.h always enables the multithreaded match finder.
        let windows_only: &[&str] = if msvc {
            &["lzma_LzFindMt.o", "lzma_Threads.o"]
        } else {
            &[]
        };
        let files: Vec<_> = objects
            .split_whitespace()
            .chain(windows_only.iter().copied())
            .filter_map(|word| word.strip_suffix(".o"))
            // MSVC: Crunch's own Win32 platform layer.
            .map(|name| match name {
                "crn_threading_pthreads" if msvc => "crn_threading_win32",
                name => name,
            })
            .map(|name| source.join(format!("{name}.cpp")))
            .filter(|file| file.is_file())
            .collect();
        if msvc {
            build.flag("/FIstdint.h").define("WIN32", None);
        } else {
            // Portable ANSI path with C++14 standard-library threading (no pthreads/x86 asm).
            build
                .flag("-include")
                .flag("stdint.h")
                .define("CRNLIB_ANSI_CPLUSPLUS", "1")
                .define("UNBOUND_CRUNCH_STD_THREADS", "1");
        }
        build
            .files(files)
            .file(adapter)
            .include(native)
            .include(&source)
            .include(root.join("inc"))
            .define("NDEBUG", None)
            .flag_if_supported("-fno-strict-aliasing")
            .flag_if_supported("-fno-fast-math")
            .flag_if_supported("-ffp-contract=off")
            .opt_level(2)
            .warnings(false)
            .compile("unbound_crunch");
    }

    fn build_libxmp_lite(native: &Path) {
        let prepare = native.join("libxmp_lite/source.py");
        let adapter = native.join("unbound_tracker.c");
        println!("cargo:rerun-if-changed={}", prepare.display());
        println!(
            "cargo:rerun-if-changed={}",
            native.join("pinned_source.py").display()
        );
        println!("cargo:rerun-if-changed={}", adapter.display());
        for key in [
            "XDG_CACHE_HOME",
            "UNBOUND_LIBXMP_LITE_ARCHIVE",
            "UNBOUND_OFFLINE",
            "CARGO_NET_OFFLINE",
        ] {
            println!("cargo:rerun-if-env-changed={key}");
        }
        let output = std::process::Command::new(python())
            .arg(&prepare)
            .output()
            .expect("running the libxmp-lite dependency preparation");
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let root = PathBuf::from(String::from_utf8(output.stdout).unwrap().trim());
        println!("cargo:rerun-if-changed={}", root.display());
        let mut sources: Vec<PathBuf> = Vec::new();
        for dir in ["src", "src/loaders"] {
            for entry in std::fs::read_dir(root.join(dir))
                .unwrap_or_else(|e| panic!("reading libxmp-lite/{dir}: {e}"))
            {
                let path = entry.unwrap().path();
                if path.extension().is_some_and(|e| e == "c")
                    && path.file_name().is_some_and(|n| n != "win32.c")
                {
                    sources.push(path);
                }
            }
        }
        sources.sort();
        sources.push(adapter);
        cc::Build::new()
            .files(&sources)
            .include(root.join("include/libxmp-lite"))
            .include(root.join("src"))
            .define("LIBXMP_CORE_PLAYER", None)
            .define("LIBXMP_STATIC", None)
            .define("_REENTRANT", None)
            .define("NDEBUG", None)
            .opt_level(2)
            .flag_if_supported("-ffp-contract=off")
            .warnings(false)
            .compile("unbound_tracker");
    }
}
