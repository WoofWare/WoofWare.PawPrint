namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ReflectionInvokeThroughEmittedStub.cs`.
[<ImpureGuests>]
module ReflectionInvokeThroughEmittedStub =

    let registrations () : ImpureRegistration list =
        [
            // `MethodInfo.Invoke` from its second call onwards, which runs through the
            // `InvokeStub_` dynamic method CoreLib emits. Registered with the dynamic-code
            // switch overridden, like its siblings; real .NET 10, whose default is true, returns
            // 0 from it.
            ImpureRegistration.runs
                { ImpureCase.make "ReflectionInvokeThroughEmittedStub.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
