namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineEvent.cs`.
[<ImpureGuests>]
module TypeBuilderDefineEvent =

    /// `TypeBuilderDefineEvent.cs` has defined events in modules `Ref`, `Flags`, `Inter` and `S11`, among
    /// others. No API shows an Event row's event type, a dynamic module's EventMap or EventPtr, or the
    /// MethodSemantics rows in the order added, so this checks them as the guest's measured tokens imply:
    /// `Ref`'s Event rows, each with its owner (`A` is TypeDef 2, `G` 3 and `B` 4), name, flags and event type
    /// (TypeRef 2 is `Action`, 5 `EventHandler`; each TypeSpec RID is the one the guest's TypeSpec probes
    /// leave for it, the two `Action<int>` events sharing 10); `Flags`' flags column; `Inter`'s EventMap, in
    /// first-event order (`B`, `A`, `C`, `E`), and the EventPtr that `A`'s interleaved events need; and
    /// `S11`'s MethodSemantics rows, a property's and an event's of one RID interleaved.
    let private assertEventRows (state : IlMachineState) : unit =
        let scopeOf (name : string) =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                $"%s{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith $"the guest's dynamic assembly %s{name} is not loaded")

        let rows (scope : EmitScope) =
            EmitScope.events scope
            |> Seq.map (fun row -> row.Owner.Rid, EmitScope.stringAt row.Name scope, int row.Flags, row.EventType)
            |> List.ofSeq

        let action = TypeDefOrRef.TypeRef (TypeRefRid 2)
        let typeSpec (rid : int) = TypeDefOrRef.TypeSpec (TypeSpecRid rid)

        rows (scopeOf "Ref")
        |> shouldEqual
            [
                2, "E0", 0, action
                2, "E1", 0, action
                2, "a", 0, action
                2, "ByRef", 0, typeSpec 2
                2, "Ptr", 0, typeSpec 4
                2, "Arr", 0, typeSpec 6
                2, "Open", 0, typeSpec 8
                2, "AI1", 0, typeSpec 10
                2, "AI2", 0, typeSpec 10
                3, "OfT", 0, typeSpec 12
                2, "OfA", 0, TypeDefOrRef.TypeDef (TypeDefRid 2)
                2, "OfG", 0, typeSpec 15
                2, "EH", 0, TypeDefOrRef.TypeRef (TypeRefRid 5)
                2, "E1", 0, action
                2, "Acc", 0, action
                4, "F", 0, action
            ]

        rows (scopeOf "Flags")
        |> List.map (fun (_, _, flags, _) -> flags)
        |> shouldEqual (
            [ for i in 0..15 -> if i = 10 then 0 else 1 <<< i ]
            @ List.replicate 16 0
            @ [ 0 ; 0x0200 ; 0xFBFF ; 0xFBFE ; 0xFBFF ; 0x0200 ; 0 ; 0xFBFE ; 0xFBFF ]
        )

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write (scopeOf "Inter"))
        use _ = pe

        EmitScopeGen.mapRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.EventMap
        |> shouldEqual [ 3, 1 ; 2, 3 ; 4, 7 ; 6, 10 ]

        EmitScopeGen.pointerRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.EventPtr
        |> shouldEqual (Some [ 1 ; 5 ; 2 ; 4 ; 6 ; 8 ; 3 ; 7 ; 10 ; 9 ; 11 ])

        EmitScope.methodSemantics (scopeOf "S11")
        |> Seq.map (fun row ->
            let association =
                match row.Association with
                | HasSemantics.Property property -> "Property", property.Rid
                | HasSemantics.Event ev -> "Event", ev.Rid

            int row.Semantics, row.Method.Rid, association
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, 1, ("Property", 1)
                8, 2, ("Event", 1)
                4, 3, ("Property", 1)
                16, 4, ("Event", 1)
                4, 5, ("Event", 1)
                1, 6, ("Property", 1)
                8, 7, ("Event", 1)
                2, 8, ("Property", 1)
                4, 9, ("Event", 1)
                32, 10, ("Event", 1)
                32, 11, ("Event", 1)
            ]

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_DefineEvent` and the Event association of `TypeBuilder_DefineMethodSemantics`:
            // events of several types, their accessors interleaved with a property's, modules either side
            // of 25 MethodSemantics rows, and what reflection reads back; `assertEventRows` reads the rows
            // no guest can see. Dynamic-code switch overridden
            // to true like its siblings; measured to exit 0 on real .NET 10 and 11 (a control with check
            // 3 inverted exits 3 on both).
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineEvent.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertEventRows
                }
        ]
