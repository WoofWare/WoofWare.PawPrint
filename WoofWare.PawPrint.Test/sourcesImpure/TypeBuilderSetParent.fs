namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderSetParent.cs`.
[<ImpureGuests>]
module TypeBuilderSetParent =

    let registrations () : ImpureRegistration list =
        [
            // `TypeBuilder_SetParentType`, which `TypeBuilder.CreateType` calls for a type with a
            // parent: two static classes, one of them reparented after `DefineType`, and a value
            // type, none of which reaches `SetMethodIL`. Dynamic-code switch overridden to true like
            // its siblings; verified by hand to exit 0 on real .NET 10.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderSetParent.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
