namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `ModuleBuilderMemberRefOfMethodInfo.cs`.
[<ImpureGuests>]
module ModuleBuilderMemberRefOfMethodInfo =

    /// `ModuleBuilderMemberRefOfMethodInfo.cs` has asked for eleven method tokens, and nine distinct
    /// methods. A guest cannot read a member reference's parent or signature, so this checks the rows its
    /// dynamic module's scope ends with, which are what .NET 10 reports for each token: each TypeRef is
    /// the method's declaring type, and each signature the method's own bytes.
    let private assertMemberRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                "", "IThing"
                "System", "Object"
                "System", "String"
                "", "Base"
                "", "Other"
                "System", "Array"
            ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (TypeRefRid 1), "get_Value", [ 0x20uy ; 0x00uy ; 0x08uy ]
                MemberRefParent.TypeRef (TypeRefRid 2), ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "ToUpper", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "ToLower", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "Concat", [ 0x00uy ; 0x02uy ; 0x0Euy ; 0x0Euy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3),
                "Concat",
                [ 0x00uy ; 0x03uy ; 0x0Euy ; 0x0Euy ; 0x0Euy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 4), "Name", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 5), "Name", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 6), "Empty", [ 0x10uy ; 0x01uy ; 0x00uy ; 0x1Duy ; 0x1Euy ; 0x00uy ]
            ]

    let registrations () : ImpureRegistration list =
        [
            // `ModuleBuilder_GetMemberRefOfMethodInfo`, through
            // `ModuleBuilder.GetMethodMetadataToken`: the MemberRef rows a dynamic module gains for
            // methods of other assemblies, found again rather than added a second time;
            // `assertMemberRefRows` checks the rows no guest can read. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "ModuleBuilderMemberRefOfMethodInfo.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertMemberRefRows
                }
        ]
