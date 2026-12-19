# Third-Party Notices

LocalSend Shelf is licensed under the MIT License (see `LICENSE`).

This project dynamically links or bundles the following third-party open-source components:

1. **.NET 10 Runtime & WPF (`Microsoft.NETCore.App` / `Microsoft.WindowsDesktop.App`)**
   - License: MIT License (Copyright (c) .NET Foundation and Contributors) — full license text bundled in [licenses/dotnet-LICENSE.txt](licenses/dotnet-LICENSE.txt)
   - Project: https://github.com/dotnet/runtime · https://github.com/dotnet/wpf
   - Note: Included inside self-contained portable Windows releases so end users can run `LocalSendShelf.exe` without separately installing .NET.

2. **Magick.NET (`Magick.NET-Q8-x64` 14.17.2)**
   - Wrapper License: Apache License 2.0 / ImageMagick License
   - Project: https://github.com/dlemstra/Magick.NET
   - Complete upstream copyright and component notices (including `libheif`, `libde265`, `libjpeg-turbo`, `libpng`, `libwebp`, `lcms2`, and all other bundled delegates): see [licenses/Magick.NET-Notice.txt](licenses/Magick.NET-Notice.txt), which is distributed alongside every binary release.
   - Note: `Magick.Native-Q8-x64.dll` is kept as a separate dynamically linked native library alongside `LocalSendShelf.exe` so users can inspect or replace it independently in accordance with LGPL-3.0 obligations for codecs such as `libheif` / `libde265`.

3. **xUnit.net** (test projects only, not shipped in release binaries)
   - License: Apache License 2.0
   - Project: https://github.com/xunit/xunit
