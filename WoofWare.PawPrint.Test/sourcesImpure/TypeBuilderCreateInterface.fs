namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCreateInterface.cs`.
[<ImpureGuests>]
module TypeBuilderCreateInterface =

    /// `TypeBuilderCreateInterface.cs` has created its three interfaces, `N.IEmpty` (TypeDef 2),
    /// `IDerived` (TypeDef 3) and `IAfter` (TypeDef 4), which the runtime must have recorded as
    /// created, so that the dynamic module's scope can no longer change their members.
    let private assertInterfacesCreated (state : IlMachineState) : unit =
        let loaded = state.TypeSystem._LoadedAssemblies
        let name = "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"

        loaded.TryDynamicScope name
        |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")
        |> ignore

        [ 1 ; 2 ; 3 ; 4 ]
        |> List.map (fun rid -> loaded.IsCreatedType name (TypeDefRid rid))
        |> shouldEqual [ false ; true ; true ; true ]

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_TermCreateClass`, through `TypeBuilder.CreateType`, for three interfaces
            // without methods, one defined after the others are created; none reaches
            // `SetParentType` or `SetMethodIL`. `assertInterfacesCreated` checks the runtime
            // recorded each as created. Dynamic-code switch overridden to true like its siblings;
            // verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCreateInterface.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState = Some assertInterfacesCreated
                }
        ]
