# Third-Party Notices

LocalSend Shelf is licensed under the MIT License (see `LICENSE`).

This project links or bundles the following third-party open-source components:

1. **.NET 10 Runtime & WPF (`Microsoft.NETCore.App` / `Microsoft.WindowsDesktop.App`)**
   - License: MIT License (Copyright (c) .NET Foundation and Contributors) — full license text bundled in [licenses/dotnet-LICENSE.txt](licenses/dotnet-LICENSE.txt)
   - Project: https://github.com/dotnet/runtime · https://github.com/dotnet/wpf
   - Note: Bundled only in self-contained portable (`portable`) releases so end users can run `LocalSendShelf.exe` offline without separately installing .NET. Lightweight (`lightweight`) releases use the system-installed .NET 10 Desktop Runtime.

2. **Openize.HEIC (`Openize.HEIC` 26.9.0)**
   - License: Openize License (BSD-2-Clause derived, with HEVC/H.265 third-party patent notice; Copyright (c) 2024-2026 Openize Pty Ltd.) — full license text bundled in [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)
   - Project: https://products.openize.com/heic/net/
   - Note: Pure managed C# fallback HEIC/HEIF decoder used when Windows Imaging Component (WIC) does not have the optional Microsoft Store HEIF/HEVC extension installed.

3. **MetadataExtractor (`MetadataExtractor` 2.9.0)** *(transitive dependency of Openize.HEIC)*
   - License: Apache License 2.0 (Copyright Drew Noakes 2002-2024)
   - Project: https://github.com/drewnoakes/metadata-extractor-dotnet

4. **XmpCore (`XmpCore` 6.1.10.1)** *(transitive dependency of MetadataExtractor)*
   - License: BSD-3-Clause / Adobe XMP Library License (Copyright 2015-2021 Drew Noakes & contributors; ported from Adobe XMP SDK)
   - Project: https://github.com/drewnoakes/xmp-core-dotnet

5. **xUnit.net** (test projects only, not shipped in release binaries)
   - License: Apache License 2.0
   - Project: https://github.com/xunit/xunit
