namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DelegateMethodOnDynamicMethod.cs`.
[<ImpureGuests>]
module DelegateMethodOnDynamicMethod =

    let registrations () : ImpureRegistration list =
        [
            // `Delegate.Method` on a delegate bound to a dynamic method. It is the one route
            // to `Delegate_FindMethodHandle` that does *not* reach that QCall: the MethodInfo
            // is cached in `_methodBase` by `DynamicMethod.CreateDelegate`, so
            // `Delegate.GetMethodImpl` answers from there. Registered so that the handler's
            // `FunctionPointerTarget.Dynamic` refusal stays unreachable — the short-circuit
            // lives in interpreted CoreLib IL, which nothing in PawPrint enforces.
            ImpureRegistration.runs
                { ImpureCase.make "DelegateMethodOnDynamicMethod.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
