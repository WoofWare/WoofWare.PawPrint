namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ProcessPathConfigured.cs`.
[<ImpureGuests>]
module ProcessPathConfigured =

    /// Build one registration of `ProcessPathConfigured.cs`. The guest echoes
    /// the executable path it observed to stdout, so the assertion is that the
    /// bytes it printed are the UTF-8 of the path we configured — which pins the
    /// whole chain (`KernelConfig.ProcessPath` -> `withProcessPath` ->
    /// `SystemNative_GetProcessPath` -> CoreLib's `Utf8StringMarshaller` ->
    /// `Environment.ProcessPath`) to an exact value rather than a shape.
    ///
    /// Registered under more than one path below, so that a handler answering a
    /// constant instead of reading `Kernel.ProcessPath` cannot satisfy them all.
    let private processPathCase (path : string) : EndToEndTestCase =
        {
            FileName = "ProcessPathConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    ProcessPath = Some (AbsoluteUnixPath.parseOrFail "test process path" path)
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes path)
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (processPathCase "/home/pawprint/work/Guest")
            ImpureRegistration.runs (processPathCase "/usr/share/dotnet/dotnet")
            // A path whose UTF-8 encoding is longer than its character count, so
            // that a handler measuring the wrong one truncates visibly.
            ImpureRegistration.runs (processPathCase "/héllo/中文/🐶/Guest")
        ]
