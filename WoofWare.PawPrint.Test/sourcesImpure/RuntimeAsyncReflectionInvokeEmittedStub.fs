namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `RuntimeAsyncReflectionInvokeEmittedStub.cs`.
[<ImpureGuests>]
module RuntimeAsyncReflectionInvokeEmittedStub =

    let registrations () : ImpureRegistration list =
        [
            // `MethodInfo.Invoke` of runtime-async methods through the `InvokeStub_` dynamic
            // method, which binds their task-returning thunks. Registered with the dynamic-code
            // switch overridden, like its siblings; verified to exit 0 on real .NET 10 and 11,
            // whose default is true.
            ImpureRegistration.runs
                { ImpureCase.make "RuntimeAsyncReflectionInvokeEmittedStub.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
