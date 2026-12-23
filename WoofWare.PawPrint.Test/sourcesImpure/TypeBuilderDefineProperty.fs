namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineProperty.cs`.
[<ImpureGuests>]
module TypeBuilderDefineProperty =

    /// `TypeBuilderDefineProperty.cs` has defined fourteen properties in module `Props`, of `A` (TypeDef 2), `B`
    /// (3), `D` (4), `C` (6), `Other` (9) and `Named` (8), and twelve accessors. This checks each Property row's
    /// owner, name, flags and signature, and each MethodSemantics row in the order added, as real .NET 10 reports
    /// the created properties; and, from the image, the PropertyMap in first-property order (`Other`'s before
    /// `Named`'s) and the PropertyPtr that `A`'s interleaved properties need, as CoreCLR's read-write metadata
    /// holds them (read from its source: no API shows them).
    let private assertPropertyRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Props, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Props is not loaded")

        let int32 = [ 0x08uy ; 0x00uy ; 0x08uy ]

        EmitScope.properties scope
        |> Seq.map (fun row ->
            row.Owner.Rid,
            EmitScope.stringAt row.Name scope,
            int row.Flags,
            EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, "P1", 0, int32
                3, "Q1", 0x0200, [ 0x08uy ; 0x00uy ; 0x0Euy ]
                2, "P2", 0, [ 0x28uy ; 0x00uy ; 0x0Auy ]
                2, "Dup", 0, int32
                2, "Dup", 0, int32
                2, "S", 0, int32
                2, "Item", 0, [ 0x08uy ; 0x02uy ; 0x08uy ; 0x08uy ; 0x0Euy ]
                2, "Self", 0, [ 0x08uy ; 0x01uy ; 0x12uy ; 0x08uy ; 0x12uy ; 0x0Cuy ]
                4, "X", 0, int32
                6, "V", 0, [ 0x08uy ; 0x00uy ; 0x13uy ; 0x00uy ]
                9, "O", 0, int32
                8, "First", 0, int32
                8, "", 0, int32
                8, "Last", 0, int32
            ]

        EmitScope.methodSemantics scope
        |> Seq.map (fun row ->
            let property =
                match row.Association with
                | HasSemantics.Property property -> property.Rid
                | HasSemantics.Event ev -> failwith $"Props defines no event, but an accessor names Event %d{ev.Rid}"

            int row.Semantics, row.Method.Rid, property
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, 1, 2
                1, 3, 1
                2, 2, 1
                2, 4, 3
                4, 7, 3
                2, 5, 3
                4, 6, 3
                4, 8, 3
                2, 9, 6
                2, 10, 7
                2, 13, 9
                2, 14, 10
            ]

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write scope)
        use _ = pe

        EmitScopeGen.mapRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.PropertyMap
        |> shouldEqual [ 2, 1 ; 3, 8 ; 4, 9 ; 6, 10 ; 9, 11 ; 8, 12 ]

        EmitScopeGen.pointerRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.PropertyPtr
        |> shouldEqual (Some [ 1 ; 3 ; 4 ; 5 ; 6 ; 7 ; 8 ; 2 ; 9 ; 10 ; 11 ; 12 ; 13 ; 14 ])

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_DefineProperty` and `TypeBuilder_DefineMethodSemantics`: properties of several
            // types, their accessors, and modules either side of the 25 MethodSemantics rows from which
            // CoreCLR finds a property's accessors in reverse; `assertPropertyRows` reads `Props`' rows.
            // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0 on
            // real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineProperty.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertPropertyRows
                }
        ]
