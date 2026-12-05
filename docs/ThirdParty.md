# Third-party components

Image Reducer is licensed under the Mozilla Public License 2.0. Windows releases include `LICENSE` and `NOTICE.txt` beside the application. The notice links to the repository and the source tag for that release.

## Windows releases

The Windows publish directory supplies the application files for the portable ZIP and installer. It contains the following notices.

| Component | Notice in the distribution |
| --- | --- |
| Avalonia Desktop, Fluent and the other Avalonia assemblies in the publish manifest | `licenses/managed/Avalonia*/licence.md` and `NOTICE.md` |
| ANGLE, SkiaSharp, HarfBuzzSharp and their Windows native assets | License and notice files from the corresponding NuGet packages under `licenses/managed` |
| MicroCom.Runtime and Tmds.DBus.Protocol | Full upstream license texts under `licenses/managed` |
| Velopack managed library | Full upstream license under `licenses/managed/Velopack` |
| .NET runtime in the self-contained build | `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` from the runtime pack selected by the publish, under `licenses/dotnet` |
| Native worker dependencies | License and notice files from the vcpkg install under `licenses`, plus the separately published libjxl patent grant in `licenses/libjxl-PATENTS.txt` |

The dependency manifest beside the executable records resolved versions. The packaging step uses that manifest to collect and index the notices in `licenses/managed/packages.json`. NuGet packages that omit the full text use versioned copies of those files from `docs/licenses` in the repository. [Avalonia 11.3.23](https://github.com/AvaloniaUI/Avalonia/tree/03bd7e694d8ae1247663b8a9a36f536f785c2bd3) · [MicroCom.Runtime 0.11.0](https://github.com/kekekeks/MicroCom/blob/7e773759cfc1012a5d080d4129c4718a662884b0/LICENSE) · [Tmds.DBus.Protocol 0.21.3](https://github.com/tmds/Tmds.DBus/blob/8cb04f66c330b64244e996ff68f685f27f7381a0/COPYING) · [libjxl 0.13.0 patent grant](https://github.com/libjxl/libjxl/blob/v0.13.0/PATENTS)

The installer also includes `licenses/velopack` with notices for the version of the Velopack Windows bootstrapper and updater used to package it. These cover their Rust dependencies and the statically linked Microsoft WebView2 loader. [Velopack 1.2.161](https://github.com/velopack/velopack/releases/tag/1.2.161)

The native CMake worker uses the pinned vcpkg baseline in `native/vcpkg.json`. The libjxl and Brotli ports use the dedicated pinned registry revision in `native/vcpkg-configuration.json`. The Windows x64 worker statically links libjpeg-turbo 3.1.2, libjxl 0.13.0, libwebp 1.6.0, Little CMS 2.17, libpng 1.6.50, zlib 1.3.1, Highway 1.3.0, Brotli 1.2.1, nlohmann/json 3.12.0 and zimg 3.0.6. Windows file operations use operating system APIs. The zimg overlay port and source hash are in `native/ports/zimg`. The exact-area box filter is part of Image Reducer.

The Windows worker loads replaceable libheif and libde265 DLLs from the application directory. Both libraries use the GNU Lesser General Public License, version 3. Their notices are in `licenses/libheif.txt` and `licenses/libde265.txt`. Libheif links the BSD-2-Clause dav1d AV1 decoder. Its notice is in `licenses/dav1d.txt`. The overlay ports in `native/ports` record the source hashes, build options and libheif export patch. [libheif 1.23.7 source](https://github.com/strukturag/libheif/archive/refs/tags/v1.23.7.tar.gz) · [libde265 1.1.3 source](https://github.com/strukturag/libde265/archive/refs/tags/v1.1.3.tar.gz) · [dav1d 1.5.5 source](https://github.com/videolan/dav1d/archive/refs/tags/1.5.5.tar.gz)

This software is based in part on the work of the Independent JPEG Group. The Windows packages include the libjpeg-turbo license notices in `licenses/libjpeg-turbo.txt`. [libjpeg-turbo 3.1.2 redistribution terms](https://github.com/libjpeg-turbo/libjpeg-turbo/blob/3.1.2/LICENSE.md)

## Qualification and benchmark tools

The optional Exiv2 audit feature and metadata qualification tools are for development. Exiv2 at the pinned port is GPL-2.0-or-later, and the separate test target links it independently. The metadata harness calls ExifTool through its command-line interface. The resize benchmark calls separate libvips and FFmpeg/zscale programs and uses assets generated locally by the test code. [Exiv2](https://github.com/Exiv2/exiv2) · [ExifTool](https://github.com/exiftool/exiftool)
