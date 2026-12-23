namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineParameterWide.cs`.
[<ImpureGuests>]
module TypeBuilderDefineParameterWide =

    /// `TypeBuilderDefineParameterWide.cs` has defined four parameters of `Wide`, at positions 65537, 65536, 256
    /// and 65535. This checks the Sequence column, which holds each position's low sixteen bits.
    let private assertWideParamRows (state : IlMachineState) : unit =
        EmitScope.parameters (ImpureCase.dynamicScopeNamed state "Edge")
        |> Seq.map (fun row -> int row.Sequence)
        |> List.ofSeq
        |> shouldEqual [ 1 ; 0 ; 256 ; 65535 ]

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Positions that do not fit the Param row's two-byte Sequence column, on a method of 65537 parameters; `assertWideParamRows` reads the column. Measured on .NET 10 and 11 to exit 0, and a control expecting no row at position 256 exits 2 on both. It passes under PawPrint, terminal-state check included, but only with a larger step budget: it ran out of the harness's 20,000,000 steps in `SignatureHelper.AddOneArgTypeHelperWorker` while building the signature, and passed in 5 m 29 s with the budget raised to 4,000,000,000 (measured on the test build). Un-parked when one case can be given a larger budget, or when the interpreter builds such a signature within the default one. `TestEmitScopeParams` covers the truncation to sixteen bits in the meantime."""
                { ImpureCase.make "TypeBuilderDefineParameterWide.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertWideParamRows
                }
        ]
