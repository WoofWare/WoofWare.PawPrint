namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `ModuleBuilderMemberRefTranslatedSignature.cs`.
[<ImpureGuests>]
module ModuleBuilderMemberRefTranslatedSignature =

    /// `ModuleBuilderMemberRefTranslatedSignature.cs` has asked for references to four CoreLib methods
    /// whose signatures name CoreLib types, and for two of those types. A guest cannot read a TypeRef's
    /// scope or a member reference's signature, so this checks the rows its dynamic module's scope ends
    /// with, as .NET 10 reports them: each TypeRef a translated signature names is scoped by CoreLib's
    /// AssemblyRef, or by the TypeRef of the type enclosing it, and is the row `GetTypeRef` gives the
    /// parent or the type when it asks first or later.
    let private assertTranslatedSignatureRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System.Private.CoreLib" ]

        let coreLib =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 1 scope).Value

        let typeRef (rid : int) =
            (EmitScope.tryTypeRefRid rid scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                coreLib, "System", "Type"
                coreLib, "System", "Guid"
                coreLib, "System", "Environment"
                ResolutionScope.TypeRef (typeRef 3), "", "SpecialFolder"
                coreLib, "System", "String"
                coreLib, "System.Collections.Generic", "IEnumerable`1"
            ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (typeRef 1), "GetType", [ 0x00uy ; 0x01uy ; 0x12uy ; 0x05uy ; 0x0Euy ]
                MemberRefParent.TypeRef (typeRef 2), "Parse", [ 0x00uy ; 0x01uy ; 0x11uy ; 0x09uy ; 0x0Euy ]
                MemberRefParent.TypeRef (typeRef 3), "GetFolderPath", [ 0x00uy ; 0x01uy ; 0x0Euy ; 0x11uy ; 0x11uy ]
                MemberRefParent.TypeRef (typeRef 5),
                "Join",
                [
                    0x00uy
                    0x02uy
                    0x0Euy
                    0x0Euy
                    0x15uy
                    0x12uy
                    0x19uy
                    0x01uy
                    0x0Euy
                ]
            ]

    let registrations () : ImpureRegistration list =
        [
            // `ModuleBuilder_GetMemberRefOfMethodInfo` for signatures that name CoreLib types by
            // TypeDef, which the emitter translates into TypeRefs of the dynamic module;
            // `assertTranslatedSignatureRows` reads the rows. Dynamic-code switch overridden to true
            // like its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "ModuleBuilderMemberRefTranslatedSignature.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertTranslatedSignatureRows
                }
        ]
