# Licenses and notices

Release archives collect license texts and notices in this directory:

- `SCPSL-ModPatch/LICENSE.txt`: copied from the repository's root `LICENSE`.
- `Il2CppDumper/` contains the license and build provenance for the vendored c01ns release. [Vendored build](Il2CppDumper/README.md)
- `Unity/NOTICE.txt`: attribution and software-terms link for the bundled clean Unity launchers.
- `NuGet/<package>/<version>/` contains the notices for each bundled NuGet dependency. For packages with only an SPDX expression, `PackageSources/packages.json` can pin the package version to its NuGet repository commit and corresponding source notices.
- `runtime/<package>/<version>/`: notices from the .NET runtime packs embedded in the standalone executable. The framework-dependent package does not redistribute these runtimes.

Unlicense and optional FASM executables are not included in the release archives. When unpacking a protected DLL in the GUI, ModPatch can download the pinned [Unlicense 0.4.0 x64 release](https://github.com/ergrelet/unlicense/releases/tag/0.4.0) directly from upstream and verify its archive and executable SHA-256 hashes. Users can also supply Unlicense separately. Its source and GPL-3.0 license are available in the [upstream repository](https://github.com/ergrelet/unlicense/tree/0.4.0).
