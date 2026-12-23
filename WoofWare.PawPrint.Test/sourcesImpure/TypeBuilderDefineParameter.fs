namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineParameter.cs`.
[<ImpureGuests>]
module TypeBuilderDefineParameter =

    /// A scope's Param rows in RID order, each its method's RID, its Sequence, its Flags and its name; and, from
    /// the image, the `ParamPtr` table, if it has one.
    let private paramRowsOf (scope : EmitScope) : (int * int * int * string) list * int list option =
        let rows =
            EmitScope.parameters scope
            |> Seq.map (fun row -> row.Owner.Rid, int row.Sequence, int row.Flags, EmitScope.stringAt row.Name scope)
            |> List.ofSeq

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write scope)
        use _ = pe
        rows, EmitScopeGen.paramPtrRows pe reader

    /// `TypeBuilderDefineParameter.cs` has defined parameters in modules `Order`, `Dup` and
    /// `DirectTableThenSlide`. This checks each module's Param rows, which are CoreCLR's in CoreCLR's RID order,
    /// duplicates included; and, from the image, each `ParamPtr` table, which lists every method's rows by
    /// Sequence with ties in RID order, as CoreCLR's read-write metadata holds it (read from its source: no API
    /// shows it). Reflection cannot see a slide, so this is what checks one.
    let private assertParamRows (state : IlMachineState) : unit =
        paramRowsOf (ImpureCase.dynamicScopeNamed state "Order")
        |> shouldEqual (
            [
                1, 3, 0, "c"
                1, 1, 0, "a"
                1, 0, 0, "ret"
                1, 2, 0, "b"
                3, 1, 0, "w"
                2, 1, 0, "x"
                4, 1, 0, "z"
                2, 2, 0, "y"
                4, 0, 0, "qret"
            ],
            Some [ 3 ; 2 ; 4 ; 1 ; 6 ; 8 ; 5 ; 9 ; 7 ]
        )

        paramRowsOf (ImpureCase.dynamicScopeNamed state "Dup")
        |> shouldEqual (
            [
                1, 1, 0x0002, "first"
                1, 1, 0x0001, "second"
                2, 0, 0, "r1"
                2, 0, 0, "r2"
                3, 1, 0, "x"
                3, 1, 0, "y"
                3, 1, 0, "z"
                4, 2, 0, "b1"
                4, 1, 0, "a"
                4, 2, 0, "b2"
                5, 1, 0, "a"
                5, 0, 0, "r"
                5, 1, 0, "b"
            ],
            Some [ 1 ; 2 ; 3 ; 4 ; 5 ; 6 ; 7 ; 9 ; 8 ; 10 ; 12 ; 11 ; 13 ]
        )

        paramRowsOf (ImpureCase.dynamicScopeNamed state "DirectTableThenSlide")
        |> shouldEqual (
            [
                3, 1, 0, "z"
                1, 2, 0, "b"
                1, 1, 0, "a"
                2, 2, 0, "d"
                2, 1, 0, "c"
                2, 0, 0, "r"
                3, 0, 0, "zr"
            ],
            Some [ 3 ; 2 ; 6 ; 5 ; 4 ; 7 ; 1 ]
        )

    let registrations () : ImpureRegistration list =
        [
            // `MethodBuilder.DefineParameter` and `ConstructorBuilder.DefineParameter`, read back through
            // reflection; `assertParamRows` reads the Param rows of three of its modules. Dynamic-code switch
            // overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0, and a control
            // naming `Slide`'s first row the winner exits 80 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineParameter.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertParamRows
                }
        ]
