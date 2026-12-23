namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineMethodImpl.cs`.
[<ImpureGuests>]
module TypeBuilderDefineMethodImpl =

    /// `TypeBuilderDefineMethodImpl.cs` has defined five method overrides, none of them of a created
    /// type. A guest cannot read a MethodImpl row, so this checks the rows its dynamic module's scope
    /// ends with, in the order the guest defined them: the types are I (2), A (3) and B (4), and the
    /// methods I.M (1), B.M (2), A.get_Value (3), A.M (4) and A.ToString (5).
    let private assertMethodImplRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let typeRefName (rid : TypeRefRid) =
            let row = (EmitScope.typeRefs scope).[rid.Rid - 1]
            EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            match row.Parent with
            | MemberRefParent.TypeRef parent -> typeRefName parent, EmitScope.stringAt row.Name scope
            | parent -> failwith $"the guest's member references are all of TypeRefs, but one is of %O{parent}"
        )
        |> List.ofSeq
        |> shouldEqual [ ("", "IThing"), "get_Value" ; ("System", "Object"), "ToString" ]

        let methodDef (rid : int) =
            MethodDefOrRef.MethodDef (MethodDefRid rid)

        let memberRef (rid : int) =
            MethodDefOrRef.MemberRef (MemberRefRid rid)

        EmitScope.methodImpls scope
        |> Seq.map (fun row -> row.Class.Rid, row.Body, row.Declaration)
        |> List.ofSeq
        |> shouldEqual
            [
                4, methodDef 2, methodDef 1
                3, methodDef 3, memberRef 1
                3, methodDef 4, methodDef 1
                3, methodDef 3, memberRef 1
                3, methodDef 5, memberRef 2
            ]

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_DefineMethodImpl`, through `TypeBuilder.DefineMethodOverride`: the
            // MethodImpl rows a dynamic module gains, one for each call, duplicates included;
            // `assertMethodImplRows` checks the rows no guest can read. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineMethodImpl.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertMethodImplRows
                }
        ]
