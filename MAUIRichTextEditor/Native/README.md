# editor-core native binaries

Rust core from [ApolloHG/react-native-rich-text-editor](https://github.com/ApolloHG/react-native-rich-text-editor) v2.5.0 (Apache-2.0, see `LICENSE-editor-core.txt`).
Notices for the third-party crates and Rust standard library compiled into these binaries: `THIRD_PARTY_NOTICES.md`, `RUST-STANDARD-LIBRARY-NOTICES.html` (copied from the same npm release). Keep them with any redistribution.

| Path | Source |
|---|---|
| `EditorCore.xcframework/ios-arm64`, `ios-arm64_x86_64-simulator` | npm `@apollohg/react-native-rich-text-editor@2.5.0` → `rust/ios/EditorCore.xcframework.tar.xz` |
| `EditorCore.xcframework/ios-arm64_x86_64-maccatalyst` | built from source (not shipped upstream) |
| `android/<abi>/libeditor_core.so` | npm package → `rust/android/<abi>/libeditor_core.so.xz` |

## Rebuilding the Mac Catalyst slice

Requires Rust 1.95.0 (`rustup target add aarch64-apple-ios-macabi x86_64-apple-ios-macabi`).

```sh
cd react-native-rich-text-editor/rust/editor-core
for t in aarch64-apple-ios-macabi x86_64-apple-ios-macabi; do
  IPHONEOS_DEPLOYMENT_TARGET=15.0 cargo rustc --release --lib --target $t --crate-type staticlib
done
lipo -create target/{aarch64,x86_64}-apple-ios-macabi/release/libeditor_core.a -output /tmp/cat/libeditor_core.a
xcodebuild -create-xcframework \
  -library <ios-arm64>/libeditor_core.a \
  -library <ios-arm64_x86_64-simulator>/libeditor_core.a \
  -library /tmp/cat/libeditor_core.a \
  -output EditorCore.xcframework
```

When upgrading the core, keep the binaries and `RichText/Core/EditorCoreNative.cs` in sync
(the FFI signatures are listed in upstream `ios/editor_coreFFI/editor_coreFFI.h`).
