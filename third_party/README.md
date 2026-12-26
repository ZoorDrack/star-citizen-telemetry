# Dependencies distributed with Relay

Relay is an unofficial, independent, free community application. It is neither endorsed nor supported by Roberts Space Industries or Cloud Imperium Games.

- [Star Citizen SDK](https://github.com/cig-oss/starcitizen-sdk/tree/6142464dc436238ea2b69ba714de5605272742ea) © Cloud Imperium Games. The two unmodified Alpha 5.0.0 Protocol Buffers files under `sc-sdk/proto` are compiled into C# with Grpc.Tools. No SDK viewer, game assets or gameplay commands are used. See `sc-sdk/LICENSE` and `sc-sdk/NOTICE`.
- [Play](https://github.com/google/fonts/tree/main/ofl/play) Regular and Bold, unmodified. Copyright 2011 Jonas Hecksher, Playtypes, e-types AS. SIL OFL 1.1 in `play/OFL.txt`.
- [LibreHardwareMonitorLib 0.9.6](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/v0.9.6), [BlackSharp.Core](https://github.com/Blacktempel/BlackSharp), [DiskInfoToolkit](https://github.com/Blacktempel/DiskInfoToolkit) and [RAMSPDToolkit-NDD](https://github.com/Blacktempel/RAMSPDToolkit). These libraries are unmodified. Source is available at the linked repositories. MPL 2.0 and upstream notices in `lhm/`.
- [.NET](https://github.com/dotnet/runtime), [Windows Desktop](https://github.com/dotnet/winforms) and Microsoft extensions. MIT and third-party notices in `dotnet/`. Mono.Posix.NETStandard © Microsoft Corporation, see `mono/`.
- [SkiaSharp](https://github.com/mono/SkiaSharp), MIT and native notices in `skia/`.
- [gRPC for .NET](https://github.com/grpc/grpc-dotnet), Apache 2.0 in `grpc/`. [HIDSharp](https://software.seekye.com/hidsharp), Apache 2.0 in `hidsharp/`.
- [Google.Protobuf](https://github.com/protocolbuffers/protobuf), BSD 3-Clause in `protobuf/`.
- [ZstdSharp.Port 0.9.1](https://github.com/oleg-st/ZstdSharp/tree/a241a74ab821c7d28fca8a04ec8e3aa0d397bad5), MIT in `zstdsharp/LICENSE`. Used to compress synthetic telemetry batches.

See [the project](https://github.com/ZoorDrack/star-citizen-telemetry) for package lock files and build instructions.
