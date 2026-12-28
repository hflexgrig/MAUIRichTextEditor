# MAUIRichTextEditor

A native rich text editor for .NET MAUI (iOS, Mac Catalyst, Android) backed by a Rust editing engine.

The document model, editing commands, undo/redo and HTML/JSON serialization run in the
Rust **editor-core** library, called directly from C# via P/Invoke. The UI is the platform's
own text view (`UITextView` on iOS and Mac Catalyst, `EditText` on Android). No WebView is used.

<p align="center">
  <img src="docs/demo.gif" width="320" alt="Typing, formatting and editing in the MAUI rich text editor on iPhone">
</p>

## Features

- Bold, italic, underline, strikethrough, inline code
- Headings (H1–H3), bullet and numbered lists with indent/outdent, blockquotes, code blocks, horizontal rules
- Images: pick from the photo library or take a photo with the camera, stored locally (or uploaded via your own `IImageUploader`), rendered natively and scaled to fit; `https`, `file`, `data:` and app-relative sources
- Tables edited in place: tap a cell to type in it (a live native text view over the cell), Tab to move between cells, formatting and lists inside cells, add/remove rows and columns, header row, delete table
- Undo / redo
- HTML and ProseMirror JSON output

## Requirements

- .NET 11 SDK with the `maui` workload
- Xcode (iOS / Mac Catalyst) or the Android SDK
- Git LFS (`git lfs install`) — the native libraries in `MAUIRichTextEditor/Native/` are stored with LFS

## Build

```sh
cd MAUIRichTextEditor
dotnet build -t:Run -f net11.0-maccatalyst   # or net11.0-ios / net11.0-android
```

## Project layout

| Path | Contents |
|---|---|
| `MAUIRichTextEditor/RichText/Core/` | P/Invoke bindings, render model, editing session |
| `MAUIRichTextEditor/RichText/Handlers/` | Platform handlers (iOS/Mac Catalyst, Android) |
| `MAUIRichTextEditor/RichText/Images/` | Image loading/caching, `IImageUploader`, `LocalImageStore` |
| `MAUIRichTextEditor/RichText/Core/Schemas/` | Editor schema passed to the core (ProseMirror nodes + tables) |
| `MAUIRichTextEditor/Native/` | Prebuilt editor-core binaries and their notices |

## Acknowledgements

The editing engine is **editor-core** from
[ApolloHG/react-native-rich-text-editor](https://github.com/ApolloHG/react-native-rich-text-editor)
(Apache-2.0). This project is not affiliated with or endorsed by ApolloHG.

## License

Licensed under the [Apache License, Version 2.0](LICENSE). See [NOTICE](NOTICE) for attribution.

Third-party components compiled into the native libraries keep their own licenses; see
[`THIRD_PARTY_NOTICES.md`](MAUIRichTextEditor/Native/THIRD_PARTY_NOTICES.md) and
[`RUST-STANDARD-LIBRARY-NOTICES.html`](MAUIRichTextEditor/Native/RUST-STANDARD-LIBRARY-NOTICES.html).
