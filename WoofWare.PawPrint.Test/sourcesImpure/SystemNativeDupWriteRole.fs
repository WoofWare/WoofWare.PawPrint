namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `SystemNativeDupWriteRole.cs`.
[<ImpureGuests>]
module SystemNativeDupWriteRole =

    let registrations () : ImpureRegistration list =
        [
            // Writes through descriptors produced by `dup(2)` and asserts
            // the bytes land under the role of the *shared* open file
            // description, not under some default. A wiring regression
            // that lost the role on the dup path — routing every duped
            // descriptor to stdout, say — is invisible to the registry's
            // own property tests, which never reach the Write handler.
            //
            // PawPrint-only because OutputLog has no real-runtime
            // counterpart; the cross-runtime half of this contract is
            // sourcesPure/SystemNativeDupWrite.cs, which asserts the same
            // routing through return values without emitting bytes.
            ImpureRegistration.runs
                { ImpureCase.make "SystemNativeDupWriteRole.cs" OraclePolicy.Never with
                    AssertTerminalState =
                        Some (fun state ->
                            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                            |> Seq.toArray
                            |> shouldEqual [| 0x61uy ; 0x62uy |]

                            OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                            |> Seq.toArray
                            |> shouldEqual [| 0x7Auy |]
                        )
                }
        ]
