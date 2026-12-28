# CoreVey X 1.5 — Third-party notices

**CoreVey X** original source code is licensed under the **MIT License** (`© 2026 Md. Arafat Islam`).
Third-party libraries, bundled command-line tools, and upstream algorithmic adaptations remain owned by their respective authors under their original licenses. CoreVey X does **not** claim that third-party components are MIT licensed.

## Offline data and redistribution review

The 1.5.1-beta manual download omits SDI indexes, the torrent descriptor and DriverPacks. The 1.5.0-beta baseline contains 68 R2611 indexes under `Data/SdiIndexes`. The [SDI project](https://sdi-tool.org/download/) and the data have separate review requirements. Verify the exact data provenance and redistribution terms before including them in a package.

Each package includes `ThirdParty/inventory.json` with resolved NuGet versions, source references, package metadata and available license files. DiskInfoToolkit, BlackSharp.Core, RAMSPDToolkit-NDD and LibreHardwareMonitorLib declare MPL-2.0 in the reviewed packages. Check [source availability](https://www.mozilla.org/en-US/MPL/2.0/FAQ/) for the exact builds. Retain smartmontools COPYING and SOURCE_OFFER, verify corresponding source for the executable and drive database, and review the [7zr binary](https://www.7-zip.org/download.html) separately. The packaged review inputs identify the files covered by the publisher's assessment.

---

## 1. Bundled & Linked Dependencies

| Component | Version / Commit | License | Author / Project | Role & Distribution Model |
|---|---|---|---|---|
| **.NET 10 LTS & WPF** | `10.0 LTS` | MIT | Microsoft / .NET Foundation | Runtime & Windows desktop UI framework |
| **Microsoft.Extensions.DependencyInjection**, **Microsoft.Extensions.DependencyInjection.Abstractions** | `10.0.16` | MIT | Microsoft | Service registration and resolution |
| **System.Management** | `10.0.16` | MIT | Microsoft | Windows management queries |
| **System.IO.Ports** | `10.0.3` | MIT | Microsoft | Serial port support |
| **LibreHardwareMonitorLib** | `0.9.6` | MPL-2.0 | LibreHardwareMonitor Contributors | Hardware sensor telemetry (NuGet package, unmodified) |
| **[Hind Siliguri](https://github.com/google/fonts/tree/main/ofl/hindsiliguri)** | Regular, SemiBold, Bold | SIL OFL 1.1 | Copyright © 2015 Indian Type Foundry | Embedded Bengali fonts. License in `Assets/Fonts/OFL.txt` |
| **BlackSharp.Core** | `1.0.7` | MPL-2.0 | BlackSharp.Core | Shared hardware library utilities |
| **DiskInfoToolkit** | `1.1.2` | MPL-2.0 | DiskInfoToolkit | Storage device information |
| **HidSharp** | `2.6.4` | Apache-2.0 | James F. Bellinger | HID device access |
| **RAMSPDToolkit-NDD** | `1.4.2` | MPL-2.0 | RAMSPDToolkit-NDD | Memory module information |
| **Mono.Posix.NETStandard** | `1.0.0` | [Package terms](https://go.microsoft.com/fwlink/?linkid=869050) | Microsoft | POSIX compatibility library |
| **Vortice.Direct3D11**, **Vortice.DXGI**, **Vortice.D3DCompiler**, **Vortice.DirectX** | `3.8.3` | MIT | Amer Koleci (Vortice.Windows) | Managed DirectX bindings in `CoreVeyX.Worker` |
| **Vortice.Mathematics** | `2.1.0` | MIT | Amer Koleci | Graphics math types |
| **SharpGen.Runtime**, **SharpGen.Runtime.COM** | `2.4.2-beta` | MIT | SharpGenTools | Native and COM interop for graphics bindings |
| **Microsoft.Data.Sqlite**, **Microsoft.Data.Sqlite.Core** | `10.0.16` | MIT | Microsoft | Local telemetry, energy and diagnostic history |
| **SQLitePCLRaw.bundle_e_sqlite3**, **SQLitePCLRaw.core**, **SQLitePCLRaw.lib.e_sqlite3**, **SQLitePCLRaw.provider.e_sqlite3** | `2.1.14` | Apache-2.0 | Eric Sink | SQLite bindings and packaging for the public domain SQLite engine |
| **CommunityToolkit.Mvvm** | `8.4.2` | MIT | .NET Foundation | Source-generated MVVM commands & observables |
| **SharpCompress** | `0.50.12` | MIT | Adam Hathcock & Contributors | Pure-C# LZMA1 decompression (`SdiBinaryIndexReader`) and selective `.7z` driverpack extraction (`SdiDriverIndexProvider`) |
| **MonoTorrent** (`Mono.Nat`, `ReusableTasks`) | `3.0.2` (`3.0.0`, `4.0.0`) | MIT | Alan McGovern & MonoTorrent Contributors | Isolated, lazy-loaded BitTorrent client (`MonoTorrentSdiDownloadService`) for selective opt-in SDI index and driverpack acquisition |
| **7-Zip Reduced Console (`7zr.exe`)** | `26.04` | Exact binary terms require review | Igor Pavlov | Archive extraction under `tools/7zip/` |
| **Smartmontools (`smartctl.exe`)** | `7.5 (r5714)` | **GNU GPLv2** | Smartmontools Project | Bundled unmodified out-of-process CLI under `tools/smartmontools/` with `COPYING.txt` and `SOURCE_OFFER.txt` |

## 2. Permissive Upstream Source Adaptations (v1.1.3 & v1.2.0)

| Upstream Project | Repository | Pinned Commit / Version | License | Adapted Logic & Attribution |
|---|---|---|---|---|
| **open-mpi/hwloc** | `https://github.com/open-mpi/hwloc` | `560beb35f5a5bda36d6e2de383ce8d750fc3f071` | **BSD-3-Clause** | Windows `GetLogicalProcessorInformationEx(RelationAll)` record-walking strategy (`hwloc/topology-windows.c`) adapted in `WindowsHardwareTopologyService.cs` |
| **microsoft/X-Mem** | `https://github.com/microsoft/X-Mem` | `5c2d5c6bf2c899c838bf6af07fadaeb5c0a261e9` | **MIT** | Pointer-chasing random-access latency, cache-vs-RAM working sets & NUMA affinity (`LatencyBenchmark.cpp`) adapted in `MemoryBenchmarkEngine.cs` |
| **ssvb/tinymembench** | `https://github.com/ssvb/tinymembench` | `a2cf6d7e382e3aea1eb39173174d9fa28cad15f3` | **MIT** | Working-set sweep & random pointer-chase methodology (`main.c`) adapted in `MemoryBenchmarkEngine.cs` |
| **wilicc/gpu-burn** | `https://github.com/wilicc/gpu-burn` | `0d19c94dcb2e9b6858b7586a4c327674cd67113b` | **BSD-2-Clause** | Tiled FP32 SGEMM + atomic epsilon error-comparison stability kernel (`compare.cu`, `gpu_burn-drv.cpp`) ported to vendor-neutral DirectCompute 5.0 HLSL in `GpuStressEngine.cs` |
| **GpuZelenograd/memtest_vulkan** | `https://github.com/GpuZelenograd/memtest_vulkan` | `fd9ff59cde85cf11e25263e3f32d7adae0ba5e3b` | **zlib License** | Reversed-write/rotated-read GPU memory testing & atomic bit/offset diagnostics (`src/main.rs` WGSL compute shader) ported to DirectCompute 5.0 HLSL in `VramTesterEngine.cs` |
| **ip7z/7zip (Public Domain subset)** | `https://github.com/ip7z/7zip` | `d3296e39e1f1f92c7b41c0c3848e65640428d42d` | **Public Domain** (`C/LzmaEnc.c`, `C/Sha256.c` study only) | Throughput benchmarking reference study; **no** GNU LGPL or unRAR-restricted files imported |
| **CrystalDiskInfo** | `https://github.com/hiyohiyo/CrystalDiskInfo` | `v9.9.5` | **MIT** | NVMe IOCTL probe, PCIe link-speed decoding & `CheckDiskStatus` health rules adapted in `CrystalDiskInfoSmartEvaluator.cs` & `CrystalDiskStorageProbeService.cs` |
| **CrystalDiskMark** | `https://github.com/hiyohiyo/CrystalDiskMark` | `v9.0.3` | **MIT** | DiskSpd test profiles, CLI flags & peak-throughput/min-latency aggregation adapted in `CrystalDiskMarkMethodology.cs` |

## 3. Audited & Explicitly Excluded Upstream Projects (License / Trademark Protection)

The following projects were inspected at pinned commits and **excluded from source importation** into MIT-licensed modules to guarantee strict open-source license and trademark compliance:

1. **`gwoltman/prime95`** (`17537963b3cbdc5722ee6ae775c929a6238474df`): Proprietary **GIMPS EULA** (Mersenne Research, Inc., all rights reserved). Excluded.
2. **`stress-ng/stress-ng`** (`c069afde1e660d91cc26a18e11dfc7914e0ac079`): **GNU GPLv2**. Not ported into MIT modules; replaced with clean-room MIT deterministic CPU stress engine.
3. **`jnavila/memtester`** (`c6f60dd79152d4db7823a5c05dd253a1ed467a94`): **GNU GPLv2**. Not ported into MIT modules; replaced with clean-room MIT user-mode RAM integrity engine.
4. **`memtest86plus/memtest86plus`** (`e50c0cf351699f6625351c4734d7b0bcc82d9bfd`): **GNU GPLv2** (bare-metal bootloader). Not ported into MIT modules.
5. **`krrishnarraj/clpeak`** (`3891be65fc904c75ec00c0a6d37e954da1603e90`): **GNU GPLv3**. Not ported into MIT modules; replaced with original MIT Direct3D 11 & DirectCompute 5.0 HLSL GPU benchmark shaders.
6. **`eembc/coremark`** (`1f483d5b8316753a742cbf5590caf5bd0a4e4777`): Source is Apache-2.0, **however** `LICENSE.md` CoreMark® Acceptable Use Agreement Article 1.2 prohibits using the `CoreMark` trademark on any modified, derivative, or ported work. CoreVey X uses strictly original MIT integer workloads and **never** displays the `CoreMark` trademark or claims score equivalence.
7. **Optional External Tools (Not Bundled)**:
   - **PawnIO** (`v2.2.0`, `pawnio.eu`, Freeware signed binary / GPLv2 source): Never bundled; downloaded and installed only with explicit user approval and SHA-256 + Authenticode verification.
   - **Microsoft DiskSpd** (MIT source / Microsoft EULA binary): Prebuilt binary is not redistributed.



## 4. Required Preserved Copyright & License Notices

### open-mpi/hwloc (BSD-3-Clause)
```text
Copyright © 2004-2006 The Trustees of Indiana University and Indiana University Research and Technology Corporation.
Copyright © 2009-2016 Inria. All rights reserved.
Copyright © 2009-2015 Université Bordeaux, Cisco Systems, Inc.
Copyright © 2015-2016 Intel, Inc. All rights reserved.
SPDX-License-Identifier: BSD-3-Clause
```

### microsoft/X-Mem (MIT License)
```text
Copyright (c) 2014 Microsoft (Author: Mark Gottscho)
Licensed under the MIT License.
```

### ssvb/tinymembench (MIT License)
```text
Copyright © 2011-2016 Siarhei Siamashka <siarhei.siamashka@gmail.com>
Licensed under the MIT License.
```

### wilicc/gpu-burn (BSD 2-Clause License)
```text
Copyright (c) 2016-2020, Ville Timonen. All rights reserved.
Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the BSD 2-Clause conditions are met.
```

### GpuZelenograd/memtest_vulkan (zlib License)
```text
Copyright (c) 2022 galkinvv by GpuZelenograd
Licensed under the zlib License. Altered/ported HLSL DirectCompute implementation
inside CoreVey X is plainly marked as a port and is not the original Rust/Vulkan binary.
```
