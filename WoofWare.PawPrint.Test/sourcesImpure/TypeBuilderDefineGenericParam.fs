namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineGenericParam.cs`.
[<ImpureGuests>]
module TypeBuilderDefineGenericParam =

    /// `TypeBuilderDefineGenericParam.cs` has created `Box<T, U>` (TypeDef 3) and then `IOut<out V>`
    /// (TypeDef 4): one GenericParam row for each parameter, in the order `CreateType` made them, each
    /// with its number, flags and name, as .NET 10 numbers them.
    let private assertGenericParamRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let owner (rid : int) =
            TypeOrMethodDef.TypeDef (EmitScope.tryTypeDefRid rid scope).Value

        EmitScope.genericParams scope
        |> Seq.map (fun row -> row.Owner, row.Number, row.Flags, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                owner 3, 0us, System.Reflection.GenericParameterAttributes.None, "T"
                owner 3,
                1us,
                System.Reflection.GenericParameterAttributes.ReferenceTypeConstraint
                ||| System.Reflection.GenericParameterAttributes.DefaultConstructorConstraint,
                "U"
                owner 4, 0us, System.Reflection.GenericParameterAttributes.Covariant, "V"
            ]

    let registrations () : ImpureRegistration list =
        [
            // A generic TypeBuilder's parameters, which `TypeBuilder_DefineGenericParam` adds when
            // `CreateType` runs, the created generic type definition, and an instantiation of it;
            // `assertGenericParamRows` reads the rows. Dynamic-code switch overridden to true like its
            // siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderDefineGenericParam.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertGenericParamRows
                }
        ]
