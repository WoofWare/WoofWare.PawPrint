namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineType.cs`.
[<ImpureGuests>]
module TypeBuilderDefineType =

    /// `TypeBuilderDefineType.cs` has defined five types, none of them created. A guest cannot read a
    /// TypeDef row's parent, flags or interfaces until `CreateType`, so this checks the rows its
    /// dynamic module's scope ends with: the TypeRefs are IThing (1), IDisposable (2), object (3)
    /// and string (4), and each refused definition added nothing.
    let private assertDefinedTypeRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let typeRef (rid : int) =
            Some (TypeDefOrRef.TypeRef (TypeRefRid rid))

        EmitScope.typeDefs scope
        |> Seq.map (fun row ->
            EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope, row.Flags, row.Extends
        )
        |> List.ofSeq
        |> shouldEqual
            [
                "", "<Module>", System.Reflection.TypeAttributes.NotPublic, None
                "N", "A", System.Reflection.TypeAttributes.Public, typeRef 3
                "", "B", System.Reflection.TypeAttributes.NotPublic, typeRef 3
                "",
                "I",
                System.Reflection.TypeAttributes.Public
                ||| System.Reflection.TypeAttributes.Interface
                ||| System.Reflection.TypeAttributes.Abstract,
                None
                "", "C", System.Reflection.TypeAttributes.Public, Some (TypeDefOrRef.TypeDef (TypeDefRid 2))
                "D.E",
                "F",
                System.Reflection.TypeAttributes.Public
                ||| System.Reflection.TypeAttributes.Sealed,
                typeRef 3
            ]

        EmitScope.interfaceImpls scope
        |> Seq.map (fun row -> row.Class, row.Interface)
        |> List.ofSeq
        |> shouldEqual
            [
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 1)
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 2)
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 1)
                TypeDefRid 5, TypeDefOrRef.TypeDef (TypeDefRid 4)
            ]

        (EmitScope.typeRefs scope).Count |> shouldEqual 4

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_DefineType`, through `ModuleBuilder.DefineType`: the TypeDef and
            // InterfaceImpl rows a dynamic module gains, and the emitter's own duplicate check,
            // before any type is created; `assertDefinedTypeRows` checks the rows no guest can
            // read yet. Dynamic-code switch overridden to true like its
            // siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineType.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertDefinedTypeRows
                }
        ]
