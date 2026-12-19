# Third-Party Notices

LocalSend Shelf is licensed under the MIT License (see `LICENSE`).
This project dynamically links or depends on the following open-source components:

1. **Magick.NET** (`Magick.NET-Q8-x64`)
   - License: Apache License 2.0 / ImageMagick License
   - Project: https://github.com/dlemstra/Magick.NET
   - Note: The bundled `Magick.Native-Q8-x64.dll` native library includes open-source image codecs such as `libheif` and `libde265` (LGPL-3.0) to enable out-of-the-box HEIC decoding on Windows 11 without requiring paid store extensions. In accordance with LGPL-3.0, the native library is distributed as a dynamically linked DLL (`Magick.Native-Q8-x64.dll`) that users may inspect or replace independently.

2. **xUnit.net** (test projects only)
   - License: Apache License 2.0
   - Project: https://github.com/xunit/xunit
