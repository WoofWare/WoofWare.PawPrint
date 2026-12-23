namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ReflectionConstructorInvokeTwice.cs`.
[<ImpureGuests>]
module ReflectionConstructorInvokeTwice =

    let registrations () : ImpureRegistration list =
        [
            // `ConstructorInfo.Invoke` of one constructor twice, so that the second runs the
            // `InvokeStub_` dynamic method CoreLib emits, whose body is `newobj` of the reflected
            // constructor. Dynamic-code switch overridden to true like its siblings; measured to exit 0
            // on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "ReflectionConstructorInvokeTwice.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
