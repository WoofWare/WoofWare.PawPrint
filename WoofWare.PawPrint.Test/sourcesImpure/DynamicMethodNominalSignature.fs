namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodNominalSignature.cs`.
[<ImpureGuests>]
module DynamicMethodNominalSignature =

    let registrations () : ImpureRegistration list =
        [
            // A dynamic method whose signature and locals name nominal types: a struct, a
            // class, two enums, constructed generics over a class and a struct definition, a
            // struct array and a byref. `SignatureHelper` spells each with
            // ELEMENT_TYPE_INTERNAL runs naming type handles, which `DynamicSignatureDecoding`
            // reads back. Dynamic-code switch overridden to true like its siblings; verified by
            // hand to exit 0 on real .NET.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodNominalSignature.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
