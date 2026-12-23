namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `WriteLine.cs`.
[<ImpureGuests>]
module WriteLine =

    let registrations () : ImpureRegistration list =
        [
            // `Console.WriteLine("Hello, world!")` exercises the full
            // BCL stdio stack end-to-end: `Console::get_Out` descends
            // `ConsolePal::OpenStandardOutput → Interop.Sys.Dup`, then
            // the `StreamWriter` flush descends `Interop.Sys.Write`.
            // Both shims are intercepted by PawPrint's
            // FileDescriptorRegistry / EmulatedKernel. We assert on
            // the bytes the guest actually appended to the stdout
            // log, not just the exit code — a regression in the
            // encoder, the StreamWriter buffer, or the SystemNative
            // pointer decode would not change the exit code (the
            // `return 1;` runs unconditionally) but would corrupt
            // these bytes.
            ImpureRegistration.runs
                { ImpureCase.make "WriteLine.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 1
                    AssertTerminalState =
                        Some (fun state ->
                            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                            |> Seq.toArray
                            |> shouldEqual (System.Text.Encoding.UTF8.GetBytes "Hello, world!\n")

                            OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                            |> Seq.length
                            |> shouldEqual 0
                        )
                }
        ]
