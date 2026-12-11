fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    // Windows gives the main thread 1 MB of stack. A Debug build's clap code
    // alone needs about 1.7 MB before any command runs, so ask for 8 MB, as on macOS.
    if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        println!("cargo:rustc-link-arg-bins=/STACK:8388608");
    }
}
