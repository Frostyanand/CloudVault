# Third-party notices

CloudVault itself is MIT licensed. It uses the following components.

## Runtime dependency (installed separately by the setup program)
- **WinFsp** — GPLv3 with the FLOSS exception for free and open-source software (https://winfsp.dev). CloudVault talks to it through the `winfsp.net` binding (same licence).

## Libraries shipped with the app
| Component | Licence |
| --- | --- |
| .NET runtime and WPF (self-contained) | MIT |
| Microsoft.Data.Sqlite / SQLitePCLRaw / SQLite | MIT / public domain |
| Google.Apis.Drive.v3, Google.Apis.Auth | Apache-2.0 |
| StreamJsonRpc (Microsoft) | MIT |
| Serilog, Serilog.Sinks.File | Apache-2.0 |
| H.NotifyIcon.Wpf | MIT |
| CommunityToolkit.Mvvm | MIT |
| System.Security.Cryptography.ProtectedData | MIT |

## Build and test only
xUnit, Microsoft.NET.Test.Sdk, NSubstitute (MIT / Apache-2.0); WiX Toolset v5 (MS-RL) builds the installer.

## Algorithms credited
- Windows-unsafe character mapping (`NameMapper`) follows the approach of rclone `lib/encoder` (MIT).
- Request pacing and backoff follow ideas from rclone `lib/pacer` (MIT).
- Sparse cache design follows ideas from rclone `vfs/vfscache` (MIT). No rclone code is included.
