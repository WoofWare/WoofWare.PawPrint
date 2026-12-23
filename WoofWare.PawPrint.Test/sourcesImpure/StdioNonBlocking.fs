namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `StdioNonBlocking.cs`.
[<ImpureGuests>]
module StdioNonBlocking =

    /// Build one registration of `StdioNonBlocking.cs` under `platform`. The
    /// guest's own checks say what the flag does to each stream; the
    /// assertion here is that its two non-blocking writes delivered their bytes
    /// whole, to the stream each named.
    let private stdioNonBlockingCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "StdioNonBlocking.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.ASCII.GetBytes "out")

                    OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.ASCII.GetBytes "err")
                )
        }

    let registrations () : ImpureRegistration list =
        [
            // Both flavours: they answered every row alike, so a handler that
            // branched on the flavour for a standard stream would show here.
            ImpureRegistration.runs (stdioNonBlockingCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (stdioNonBlockingCase SimulatedUnixPlatform.macOsArm64)
        ]
