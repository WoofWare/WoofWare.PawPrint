namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `HostNameConfigured.cs`.
[<ImpureGuests>]
module HostNameConfigured =

    /// Build one registration of `HostNameConfigured.cs` on `platform`, with
    /// `KernelConfig.HostName` set to `name` (or left at the kernel's default for
    /// `None`). The guest prints `Dns.GetHostName()` and `Environment.MachineName`
    /// a line each, so the assertion pins the whole chain
    /// (`KernelConfig.HostName` -> `UnixBootImage.withHostName` ->
    /// `SystemNative_GetHostName` -> CoreLib's 256-byte `stackalloc` -> both
    /// properties) to exact bytes.
    let private hostNameCase (platform : SimulatedUnixPlatform) (name : string option) : EndToEndTestCase =
        let expected = defaultArg name "localhost"
        let machine = expected.Split('.').[0]

        {
            FileName = "HostNameConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    HostName =
                        name
                        |> Option.map (fun name ->
                            match UnixByteString.ofString name with
                            | Ok name -> name
                            | Error defect -> failwith $"test bug: %O{defect}"
                        )
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes (expected + "\n" + machine + "\n"))
                )
        }

    let registrations () : ImpureRegistration list =
        [
            // Two distinct executable paths, so a handler that answered a
            // constant rather than reading `Kernel.ProcessPath` fails one of
            // them. An apphost-shaped path and a muxer-shaped one, which are the
            // two things a real `Environment.ProcessPath` actually reports.
            // The kernel's default, which is part of the replay contract; then
            // configured names on each flavour, among them the longest each
            // flavour's kernel holds (64 bytes on Linux; 255 on Darwin, which
            // with its terminator fills CoreLib's 256-byte buffer exactly).
            ImpureRegistration.runs (hostNameCase SimulatedUnixPlatform.linuxX64 None)
            ImpureRegistration.runs (hostNameCase SimulatedUnixPlatform.linuxX64 (Some "pawprint-test.example.org"))
            ImpureRegistration.runs (hostNameCase SimulatedUnixPlatform.linuxX64 (Some (String.replicate 64 "h")))
            ImpureRegistration.runs (hostNameCase SimulatedUnixPlatform.macOsArm64 (Some "pawprint-mac.local"))
            ImpureRegistration.runs (
                hostNameCase SimulatedUnixPlatform.macOsArm64 (Some (String.replicate 251 "h" + ".lan"))
            )
        ]
