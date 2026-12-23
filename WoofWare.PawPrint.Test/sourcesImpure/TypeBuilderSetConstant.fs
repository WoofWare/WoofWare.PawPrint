namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderSetConstant.cs`.
[<ImpureGuests>]
module TypeBuilderSetConstant =

    /// <summary>
    /// <c>TypeBuilderSetConstant.cs</c> has set constants in its modules <c>Values</c> and <c>Second</c>. This checks
    /// every Constant row of each, in the scope's order (the order of each owner's first constant), by its owner's
    /// token, its element type and its blob, and each owner's flags: the <c>CLASS</c> blob's four zero bytes and the
    /// blobs an empty string leaves in a row are checked nowhere else in a guest.
    /// </summary>
    let private assertSetConstantRows (state : IlMachineState) : unit =
        let hex (text : string) : byte list =
            text.Split (' ', StringSplitOptions.RemoveEmptyEntries)
            |> Seq.map (fun b -> Convert.ToByte (b, 16))
            |> List.ofSeq

        let rows (scope : EmitScope) =
            EmitScope.constants scope
            |> Seq.map (fun row -> row.Parent.Token, int row.Type, List.ofSeq (EmitScope.blobAt row.Value scope))
            |> List.ofSeq

        let flagsOf (scope : EmitScope) (token : int) : int =
            let rid = token &&& 0x00FFFFFF

            match token >>> 24 with
            | 0x04 -> int (EmitScope.fields scope).[rid - 1].Flags
            | 0x08 -> int (EmitScope.parameters scope).[rid - 1].Flags
            | 0x17 -> int (EmitScope.properties scope).[rid - 1].Flags
            | _ -> failwith $"0x%08x{token} owns no constant"

        // `Values`: case i's parameter (Param 2i+1), return parameter (Param 2i+2), static literal field (Field 2i+1),
        // instance field (Field 2i+2) and property (Property i+1), each given the case's value, in that order, as
        // measured on real .NET 10 and 11 (`setconstant/probe`, scenario `values`).
        let valueCases : (int * string) list =
            [
                0x02, "01"
                0x03, "78 00"
                0x04, "FB"
                0x05, "C8"
                0x06, "D4 FE"
                0x07, "60 EA"
                0x08, "05 00 00 00"
                0x09, "FE FF FF FF"
                0x0A, "EF CD AB 89 67 45 23 01"
                0x0B, "FF FF FF FF FF FF FF FF"
                0x0C, "00 00 C0 3F"
                0x0D, "00 00 00 00 00 00 00 80"
                0x0E, "61 00 62 00 63 00"
                0x12, "00 00 00 00"
                // "a\0b", cut at its NUL by the QCall.
                0x0E, "61 00"
                0x0E, ""
                0x0E, "00 D8 78 00"
                0x0D, "01 00 00 00 00 00 F4 7F"
                0x03, "FF FF"
                0x0C, "01 00 C0 7F"
            ]

        let values = ImpureCase.dynamicScopeNamed state "Values"

        let valueOwners (i : int) : (int * int) list =
            [
                0x08000000 ||| (2 * i + 1), 0x1000
                0x08000000 ||| (2 * i + 2), 0x1000
                0x04000000 ||| (2 * i + 1), 0x8056
                0x04000000 ||| (2 * i + 2), 0x8006
                0x17000000 ||| (i + 1), 0x1000
            ]

        rows values
        |> shouldEqual
            [
                for i, (code, blob) in List.indexed valueCases do
                    for token, _ in valueOwners i do
                        yield token, code, hex blob
            ]

        for i in 0 .. valueCases.Length - 1 do
            for token, flags in valueOwners i do
                flagsOf values token |> shouldEqual flags

        // `Second`: sequence k's parameter (Param k+1), static literal field (Field k+1) and property (Property k+1),
        // each given the sequence's two values in turn; then `Alternate`'s `b` (Param 17) and `a` (Param 16). The row
        // keeps the second value's element type, and its blob unless that is empty (`setconstant/probe`, scenario
        // `second`, and `setconstant-decide/probe2`, scenario `odd`).
        let sequences : (int * string) list =
            [
                0x08, "07 00 00 00"
                0x0E, "78 00"
                0x0E, "61 00 62 00 63 00"
                0x0E, "05 00 00 00"
                0x08, "05 00 00 00"
                0x12, "00 00 00 00"
                0x0E, "61 00 62 00 63 00"
                0x05, "02"
                0x0E, "78 00 79 00"
                0x0E, "02"
                0x0E, "01"
                0x0E, "00 00 00 00"
                0x0E, "78 00"
                0x0E, "42 41"
                0x0E, "41 00 42 00 43 00 44 00"
            ]

        let second = ImpureCase.dynamicScopeNamed state "Second"

        let sequenceOwners (k : int) : (int * int) list =
            [
                0x08000000 ||| (k + 1), 0x1000
                0x04000000 ||| (k + 1), 0x8056
                0x17000000 ||| (k + 1), 0x1000
            ]

        rows second
        |> shouldEqual
            [
                for k, (code, blob) in List.indexed sequences do
                    for token, _ in sequenceOwners k do
                        yield token, code, hex blob

                yield 0x08000011, 0x08, hex "03 00 00 00"
                yield 0x08000010, 0x08, hex "04 00 00 00"
            ]

        for k in 0 .. sequences.Length - 1 do
            for token, flags in sequenceOwners k do
                flagsOf second token |> shouldEqual flags

        flagsOf second 0x08000010 |> shouldEqual 0x1000
        flagsOf second 0x08000011 |> shouldEqual 0x1000

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_SetConstantValue` through every builder: each element type on each owner, the managed
            // caller's conversions and refusals, second constants and the old blob an empty string keeps, enums,
            // owners out of RID order, accessors, created types, and Castle DynamicProxy's copy of default values;
            // `assertSetConstantRows` reads the rows of `Values` and `Second`. Measured on real .NET 10 and 11 to
            // exit 0, and a control expecting `"abc"` then `""` to read `""` exits 107 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderSetConstant.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertSetConstantRows
                }
        ]
