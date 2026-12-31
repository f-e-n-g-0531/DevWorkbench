# DevWorkbench and third-party notices

[返回项目首页](README.md) · [项目许可证](LICENSE)

Copyright (c) 2026 f-e-n-g-0531

DevWorkbench is licensed under the [GNU Affero General Public License, version 3 only](LICENSE)
(`AGPL-3.0-only`). It is distributed without warranty. The [source repository](https://github.com/f-e-n-g-0531/DevWorkbench)
includes the build scripts. For a published binary, select its matching version tag on
[GitHub Releases](https://github.com/f-e-n-g-0531/DevWorkbench/releases) to obtain the corresponding source.

## Runtime and command-line tools

The Tauri application uses the platform WebView and calls locally installed Git and Subversion command-line tools.
Those installations are governed by their own license terms.

## Tauri application components

Resolved versions and source locations are recorded in `pnpm-lock.yaml` and `src-tauri/Cargo.lock`.

| Component | Terms and sources |
| --- | --- |
| React, React DOM and Scheduler | MIT. Copyright (c) Meta Platforms, Inc. and affiliates. [React license](licenses/React-MIT.txt). |
| PDF.js and bundled PDF text resources | PDF.js is Apache-2.0. Redistribution terms for the bundled Adobe CMaps and Foxit and Liberation fonts are included separately. [PDF.js license](licenses/PDF.js-Apache-2.0.txt) · [Adobe CMaps license](licenses/PDF.js-CMaps.txt) · [Foxit font license](licenses/PDF.js-Foxit.txt) · [Liberation font license](licenses/PDF.js-Liberation.txt). |
| Tauri and Tauri updater | MIT or Apache-2.0. [Tauri source and licenses](https://github.com/tauri-apps/tauri) · [Updater source and licenses](https://github.com/tauri-apps/plugins-workspace/tree/v2/plugins/updater). |
| rusqlite and bundled SQLite | rusqlite MIT; SQLite public domain. [rusqlite source and license](https://github.com/rusqlite/rusqlite) · [SQLite copyright](https://www.sqlite.org/copyright.html). |
| Reqwest, Rustls, keyring-rs | Reqwest MIT or Apache-2.0, Rustls Apache-2.0/ISC/MIT, keyring-rs MIT or Apache-2.0. [Reqwest](https://github.com/seanmonstar/reqwest) · [Rustls](https://github.com/rustls/rustls) · [keyring-rs](https://github.com/hwchen/keyring-rs). |
| image, zip, quick-xml | image and quick-xml MIT or Apache-2.0, zip MIT. [image](https://github.com/image-rs/image) · [zip](https://github.com/zip-rs/zip2) · [quick-xml](https://github.com/tafia/quick-xml). |
| tar, flate2, bzip2, xz2 | MIT or Apache-2.0. [tar](https://github.com/alexcrichton/tar-rs) · [flate2](https://github.com/rust-lang/flate2-rs) · [bzip2](https://github.com/trifectatechfoundation/bzip2-rs) · [xz2](https://github.com/alexcrichton/xz2-rs). |
| sevenz-rust2 and lzma-rust2 | Apache-2.0. [License](licenses/sevenz-rust2-Apache-2.0.txt) · [sevenz-rust2](https://github.com/hasenbanck/sevenz-rust2) · [lzma-rust2](https://github.com/hasenbanck/lzma-rust2). |
| libbz2-rs-sys and liblzma | libbz2-rs-sys uses the bzip2 license. This application includes liblzma code from XZ Utils in the public domain. [bzip2 license](licenses/libbz2-rs-sys-LICENSE.txt) · [XZ Utils licensing](https://tukaani.org/xz/). |
| cap-std | Apache-2.0 with LLVM exception, Apache-2.0, or MIT. [cap-std source and licenses](https://github.com/bytecodealliance/cap-std). |

## Published WPF application components

The published WPF desktop application and its local task host include the following third-party components.
Each retains its own license and copyright notices.

| Distribution | Version | Applicable terms |
| --- | --- | --- |
| BCnEncoder.Net | 2.3.0 | MIT. Copyright 2020 Nomi Lakkala. See the [license](licenses/BCnEncoder.Net-MIT.txt). |
| CommunityToolkit.HighPerformance | 8.4.0 | MIT. Copyright © .NET Foundation and Contributors. See the [license](licenses/CommunityToolkit.HighPerformance-MIT.txt). |
| DiffPlex | 1.9.0 | Apache-2.0. See the [license](licenses/DiffPlex-Apache-2.0.txt). |
| Google.Protobuf | 3.30.2 | BSD-3-Clause. Copyright 2015 Google Inc. See the [license](licenses/Google.Protobuf-BSD.txt). |
| Microsoft.ML.Tokenizers, Microsoft.ML.Tokenizers.Data.Cl100kBase and Microsoft.ML.Tokenizers.Data.O200kBase | 2.0.1 | MIT. Copyright © Microsoft Corporation. See the [MIT license](licenses/Microsoft.Data.Sqlite-MIT.txt) and [upstream notices including OpenAI tiktoken and vocabularies](licenses/Microsoft.ML.Tokenizers-NOTICE.txt). |
| Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core | 10.0.11 | MIT. Copyright © Microsoft Corporation. See the [.NET Foundation and Contributors license](licenses/Microsoft.Data.Sqlite-MIT.txt). |
| PdfPig | 0.1.16 | Apache-2.0. See the [license](licenses/PdfPig-Apache-2.0.txt) and [upstream notices](licenses/PdfPig-NOTICES.txt). |
| SharpCompress | 0.50.12 | MIT. Copyright (c) 2014 Adam Hathcock. See the [license](licenses/SharpCompress-MIT.txt). |
| SQLitePCLRaw.bundle_e_sqlite3, SQLitePCLRaw.core, SQLitePCLRaw.provider.e_sqlite3 and SQLitePCLRaw.lib.e_sqlite3 | 2.1.12 | Apache-2.0. Copyright 2014–2024 SourceGear, LLC. See the [license](licenses/SQLitePCLRaw-Apache-2.0.txt) and the [upstream notice](licenses/SQLitePCLRaw-NOTICE.txt). |
| SQLite native library in SQLitePCLRaw.lib.e_sqlite3 | Bundled with SQLitePCLRaw 2.1.12 | Public domain. See the SQLite section of the [upstream notice](licenses/SQLitePCLRaw-NOTICE.txt). |

The published package includes this file, the project license, and the linked license texts.
