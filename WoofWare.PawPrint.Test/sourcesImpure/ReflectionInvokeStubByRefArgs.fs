namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ReflectionInvokeStubByRefArgs.cs`.
[<ImpureGuests>]
module ReflectionInvokeStubByRefArgs =

    let registrations () : ImpureRegistration list =
        [
            // Each route to the `RefArgs` invoke stub, which reads its arguments as by-ref fields
            // through an `IntPtr*`: property setters, an attribute's named properties, by-ref
            // parameters of a method of few and of many arguments, and of a constructor; each
            // invoked three times. Dynamic-code switch overridden to true like its siblings;
            // measured to exit 0 on real .NET 10 and 11, and a control expecting a wrong
            // written-back `ref` value exits 63 on both.
            ImpureRegistration.runs
                { ImpureCase.make "ReflectionInvokeStubByRefArgs.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
