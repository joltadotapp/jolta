fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    // Windows gives the main thread 1 MB of stack; ask for 8 MB, as on macOS.
    if std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        println!("cargo:rustc-link-arg-bins=/STACK:8388608");
    }
}
