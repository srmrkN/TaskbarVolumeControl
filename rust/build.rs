use std::path::{Path, PathBuf};
use std::process::Command;

fn main() {
    let manifest_dir = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let out_dir = PathBuf::from(std::env::var("OUT_DIR").unwrap());

    let manifest = manifest_dir.join("app.manifest");
    let rc_file = manifest_dir.join("app.rc");
    let icon_file = manifest_dir.join("..").join("icon.ico");

    println!("cargo:rerun-if-changed={}", manifest.display());
    println!("cargo:rerun-if-changed={}", rc_file.display());
    println!("cargo:rerun-if-changed={}", icon_file.display());

    // Embed Per-Monitor V2 DPI & Win10/11 compatibility manifest
    println!("cargo:rustc-link-arg-bins=/MANIFEST:EMBED");
    println!(
        "cargo:rustc-link-arg-bins=/MANIFESTINPUT:{}",
        manifest.display()
    );

    // Compile and link Win32 resource (application icon + version metadata)
    if let Some(rc_exe) = find_rc_exe() {
        let res_file = out_dir.join("app.res");
        let mut cmd = Command::new(&rc_exe);
        cmd.arg("/nologo").current_dir(&manifest_dir);

        // Add Windows SDK include path BEFORE input .rc file
        if let Some(include_dir) = find_sdk_include_for_rc(&rc_exe) {
            let um = include_dir.join("um");
            let shared = include_dir.join("shared");
            if um.exists() {
                cmd.arg("/I").arg(um);
            }
            if shared.exists() {
                cmd.arg("/I").arg(shared);
            }
        }

        cmd.arg("/fo").arg(&res_file).arg(&rc_file);

        let status = cmd.status().expect("failed to invoke rc.exe");
        assert!(status.success(), "rc.exe failed to compile app.rc");
        println!("cargo:rustc-link-arg-bins={}", res_file.display());
    } else {
        println!("cargo:warning=rc.exe not found; executable will be built without embedded icon/version resource");
    }
}

fn find_rc_exe() -> Option<PathBuf> {
    if Command::new("rc.exe").arg("/?").output().is_ok() {
        return Some(PathBuf::from("rc.exe"));
    }

    let kits_bin = Path::new(r"C:\Program Files (x86)\Windows Kits\10\bin");
    if let Ok(entries) = std::fs::read_dir(kits_bin) {
        let mut versions: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.is_dir())
            .collect();
        versions.sort();
        versions.reverse();
        for ver in versions {
            let candidate = ver.join("x64").join("rc.exe");
            if candidate.exists() {
                return Some(candidate);
            }
        }
    }
    None
}

fn find_sdk_include_for_rc(rc_exe: &Path) -> Option<PathBuf> {
    // ...\Windows Kits\10\bin\<ver>\x64\rc.exe -> ...\Windows Kits\10\Include\<ver>
    let ver_dir = rc_exe.parent()?.parent()?;
    let ver_name = ver_dir.file_name()?;
    let kits_root = ver_dir.parent()?.parent()?;
    let inc = kits_root.join("Include").join(ver_name);
    if inc.exists() {
        Some(inc)
    } else {
        None
    }
}
