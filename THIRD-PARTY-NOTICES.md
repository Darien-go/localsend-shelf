# Third-Party Notices

LocalSend Shelf is licensed under the MIT License (see `LICENSE`).

This project dynamically links or depends on the following third-party open-source components:

1. **Magick.NET** (`Magick.NET-Q8-x64` 14.17.2)
   - Wrapper License: Apache License 2.0 / ImageMagick License
   - Project: https://github.com/dlemstra/Magick.NET
   - Complete upstream copyright and component notices (including `libheif`, `libde265`, `libjpeg-turbo`, `libpng`, `libwebp`, `lcms2`, and all other bundled delegates): see [licenses/Magick.NET-Notice.txt](licenses/Magick.NET-Notice.txt), which is also distributed alongside every binary release.
   - Note: `Magick.Native-Q8-x64.dll` is deployed as a separate dynamically linked native library so users can inspect or replace it independently in accordance with LGPL-3.0 obligations for codecs such as `libheif` / `libde265`.

2. **xUnit.net** (test projects only, not shipped in release binaries)
   - License: Apache License 2.0
   - Project: https://github.com/xunit/xunit
