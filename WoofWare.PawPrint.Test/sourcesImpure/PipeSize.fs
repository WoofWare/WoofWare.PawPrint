namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.IO.Pipes
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeSize.cs`.
[<ImpureGuests>]
module PipeSize =

    let private hostMakesUsualPipes () : bool =
        if OperatingSystem.IsLinux () then
            use pipe = new AnonymousPipeServerStream (PipeDirection.In)
            pipe.InBufferSize = 65536
        else
            true

    /// `PipeSize.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// Compared against the real runtime on a host of the same flavour, unless it
    /// is a Linux one that does not give this process pipes of the usual 65536
    /// bytes: it gives smaller ones, and will not enlarge them, once the user's
    /// pipes hold as much as `/proc/sys/fs/pipe-user-pages-soft` allows.
    let private pipeSizeCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeSize.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle =
                if hostMakesUsualPipes () then
                    OraclePolicy.WhenHostMatchesEmulatedFlavour
                else
                    OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeSizeCase SimulatedUnixPlatform.macOsArm64)
        ]
