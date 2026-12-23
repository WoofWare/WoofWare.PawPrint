namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodStubFromModule.cs`.
[<ImpureGuests>]
module DynamicMethodStubFromModule =

    let registrations () : ImpureRegistration list =
        [
            // `ModuleHandle_GetDynamicMethod`, the QCall behind
            // `DynamicMethod.GetMethodDescriptor()`. Registered with the switch overridden to
            // true, which is the only way to ask PawPrint to exercise a dynamic-code path --
            // exactly the escape hatch `DynamicCodeSupportedOverride.cs` pins the existence of.
            // The guest's comment explains why the QCall's effect is observable without
            // executing the dynamic method, and what each non-zero exit code means.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodStubFromModule.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
