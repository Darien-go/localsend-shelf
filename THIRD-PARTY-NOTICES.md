# Third-Party Notices

LocalSend Shelf is licensed under the MIT License (see [LICENSE](LICENSE)).

This project links or bundles the following third-party components. Their complete upstream license texts are distributed alongside every binary release under `licenses/`:

1. **.NET 10 Runtime & WPF (`Microsoft.NETCore.App` / `Microsoft.WindowsDesktop.App`)**
   - License: MIT License (Copyright (c) .NET Foundation and Contributors) — full license text bundled in [licenses/dotnet-LICENSE.txt](licenses/dotnet-LICENSE.txt)
   - Project: https://github.com/dotnet/runtime · https://github.com/dotnet/wpf
   - Note: Bundled only in self-contained portable (`portable`) releases (including Microsoft runtime native components such as `D3DCompiler_47_cor3.dll`, `vcruntime140_cor3.dll`, `wpfgfx_cor3.dll`, `PresentationNative_cor3.dll`, and `PenImc_cor3.dll`) so end users can run `LocalSendShelf.exe` offline without separately installing .NET. Lightweight (`lightweight`) releases use the system-installed .NET 10 Desktop Runtime.

2. **Openize.HEIC (`Openize.HEIC` 26.9.0)**
   - License: **Openize License** (BSD-2-Clause derived, **not** an OSI-approved MIT license; Copyright (c) 2024-2026 Openize Pty Ltd.) — full license text bundled in [licenses/Openize.HEIC-LICENSE.txt](licenses/Openize.HEIC-LICENSE.txt)
   - Project: https://products.openize.com/heic/net/
   - **Important Patent Notice**: `Openize.HEIC` is used strictly as a pure managed C# fallback HEIC/HEIF decoder when Windows Imaging Component (WIC) lacks the optional Microsoft Store HEIF/HEVC extension. Per `licenses/Openize.HEIC-LICENSE.txt`, Openize does **not** grant third-party HEVC/H.265 patent licenses, and downstream distributors of end-user software are responsible for evaluating any applicable HEVC patent obligations and the indemnification clause in that license.

3. **MetadataExtractor (`MetadataExtractor` 2.9.0)** *(transitive dependency of Openize.HEIC)*
   - License: Apache License 2.0 (Copyright Drew Noakes 2002-2024) — full license text bundled in [licenses/MetadataExtractor-LICENSE.txt](licenses/MetadataExtractor-LICENSE.txt)
   - Project: https://github.com/drewnoakes/metadata-extractor-dotnet

4. **XmpCore (`XmpCore` 6.1.10.1)** *(transitive dependency of MetadataExtractor)*
   - License: BSD-3-Clause / Adobe XMP Library License (Copyright 2015-2021 Drew Noakes & contributors; ported from Adobe XMP SDK) — full license text bundled in [licenses/XmpCore-LICENSE.txt](licenses/XmpCore-LICENSE.txt)
   - Project: https://github.com/drewnoakes/xmp-core-dotnet

5. **xUnit.net** *(test projects only, not shipped in release binaries)*
   - License: Apache License 2.0
   - Project: https://github.com/xunit/xunit
