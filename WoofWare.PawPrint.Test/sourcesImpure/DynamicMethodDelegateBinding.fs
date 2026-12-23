namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodDelegateBinding.cs`.
[<ImpureGuests>]
module DynamicMethodDelegateBinding =

    let registrations () : ImpureRegistration list =
        [
            // `Delegate_BindToMethodInfo`, the QCall behind `DynamicMethod.CreateDelegate`.
            // Registered with the dynamic-code switch overridden to true, like its
            // `ModuleHandle_GetDynamicMethod` sibling, `DynamicMethodStubFromModule.cs`. The guest walks every binding
            // shape a dynamic method can produce and names what each non-zero exit code means.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodDelegateBinding.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
