namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `SystemNativeWriteSuccess.cs`.
[<ImpureGuests>]
module SystemNativeWriteSuccess =

    let registrations () : ImpureRegistration list =
        [
            // Exercises the SystemNative_Write success path: a guest that
            // DllImports SystemNative_Write directly and pushes a few
            // bytes at stdout. The pure-source test only covers the
            // error paths (negative size, bad fd, zero size); the
            // success path is impure because it appends to the
            // interpreter's `OutputLog` and we want to assert directly
            // on those bytes rather than try to capture the test
            // runner's real stdout. The guest returns 0 on success
            // (positive return from `Write`), so a regression in the
            // handler's return value or pointer decoding also surfaces
            // as a wrong exit code.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativeWriteSuccess.cs" OraclePolicy.Never with
                    AssertTerminalState =
                        Some (fun state ->
                            // The guest writes the literal "hi\n" (3 bytes) to
                            // fd 1. If the handler decoded the pointer wrong,
                            // we'd see garbage or fewer bytes here.
                            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                            |> Seq.toArray
                            |> shouldEqual [| 0x68uy ; 0x69uy ; 0x0Auy |]

                            OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                            |> fun bytes -> bytes.Length
                            |> shouldEqual 0
                        )
                }
        ]
