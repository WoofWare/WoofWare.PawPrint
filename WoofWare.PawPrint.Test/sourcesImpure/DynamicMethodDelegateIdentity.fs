namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodDelegateIdentity.cs`.
[<ImpureGuests>]
module DynamicMethodDelegateIdentity =

    let registrations () : ImpureRegistration list =
        [
            // The other half of `Delegate_BindToMethodInfo`: that the `_methodPtr` it writes is the *bound
            // method's* identity rather than a constant or a per-binding one. Separate from
            // `DynamicMethodDelegateBinding.cs` because nothing there compares two delegates, so nothing there
            // can observe `_methodPtr` at all.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodDelegateIdentity.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
