namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `GetCurrentMethodThroughForcedEmitInvoke.cs`.
[<ImpureGuests>]
module GetCurrentMethodThroughForcedEmitInvoke =

    let registrations () : ImpureRegistration list =
        [
            // `MethodBase.GetCurrentMethod()` invoked through `MethodInfo.Invoke` with the
            // invoker forced to emit from the first call: the caller is CoreLib's emitted
            // `InvokeStub_` dynamic method. Verified to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "GetCurrentMethodThroughForcedEmitInvoke.cs" OraclePolicy.Never with
                    AppContext =
                        AppContextProperties.ofMap (
                            Map.ofList
                                [
                                    "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    "Switch.System.Reflection.ForceEmitInvoke", "true"
                                ]
                        )
                }
        ]
