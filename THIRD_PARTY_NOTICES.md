# Third-party components

The [MIT License](LICENSE) covers the original Vitals PC code and documentation. Third-party components keep their own terms.

## PawnIO modules

[build.ps1](build.ps1) compresses the eight files below and embeds them in Vitals.exe. The separate [PawnIO driver](https://pawnio.eu/) is optional at runtime. Installing it is separate from building Vitals.

The corresponding module names in [PawnIO.Modules 0.2.12](https://github.com/namazso/PawnIO.Modules/tree/0.2.12) carry **LGPL-2.1-or-later** headers. See the [GNU Lesser General Public License v2.1](LICENSES/LGPL-2.1.txt). The credits below come from those source headers. The linked tag is a reference for review. The exact upstream build of the checked-in binaries is unverified.

| File in src/res | Upstream reference | Copyright | Git blob ID in Vitals |
| --- | --- | --- | --- |
| AMDFamily17.bin | [AMDFamily17.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/AMDFamily17.p) | 2025 namazso | `795107e2d150d54c9ff7fd53367f6a6c48ec0a71` |
| DellSMM.bin | [DellSMM.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/DellSMM.p) | 2026 namazso | `86785f2cf90fd095d8f2e39b71ddd1fbc36b9e69` |
| IntelMSR.bin | [IntelMSR.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/IntelMSR.p) | 2025 namazso | `47da9db96cf769363415239250d7514fa94186bc` |
| IntelPCHThermal.bin | [IntelPCHThermal.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/IntelPCHThermal.p) | 2026 M-Control Contributors | `dc0c898d3621457c4f655920f77d565a5aef461f` |
| LpcACPIEC.bin | [LpcACPIEC.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/LpcACPIEC.p) | 2023 namazso | `b1795e5dd5a561b98f356a5b6af8cebf8a68ee76` |
| LpcIO.bin | [LpcIO.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/LpcIO.p) | 2023 namazso | `d80aa0bcc73fa8ff5d787a21dfca8a1961e643d0` |
| SmbusI801.bin | [SmbusI801.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/SmbusI801.p) | 2025 Steve-Tech | `359621ebfce426dbd61d06db957deff6c04356cc` |
| SmbusPIIX4.bin | [SmbusPIIX4.p](https://github.com/namazso/PawnIO.Modules/blob/0.2.12/SmbusPIIX4.p) | 2025 Steve-Tech | `409a20a837f1a7533f2956699ed970fa58b580d0` |

### Before redistributing a build

1. Match each module against the [signed releases](https://github.com/namazso/PawnIO.Modules/releases). Record the precise upstream revision and any local modifications. Git blob IDs identify repository contents and do not authenticate the publisher.
2. Supply the applicable notices and license text with the distribution. Make the matching module source and any necessary build materials available under the applicable terms. The reference links alone do not establish a source match.
3. To rebuild with compatible replacement modules, replace the files under `src/res` using the same names and run [the build script](README.md#build--test-from-source). The driver may require signed modules.

## System and vendor interfaces

The build references Windows .NET Framework assemblies. Vitals also calls Windows APIs and available vendor interfaces such as NVIDIA NVAPI/NVML, AMD ADL and Intel IGCL. Their implementations are supplied separately by the system or driver vendor. The Vitals MIT license grants no rights to those external packages.
