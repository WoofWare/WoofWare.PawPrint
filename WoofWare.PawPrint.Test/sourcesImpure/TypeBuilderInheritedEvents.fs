namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderInheritedEvents.cs`.
[<ImpureGuests>]
module TypeBuilderInheritedEvents =

    let registrations () : ImpureRegistration list =
        [
            // `MetadataImport.Enum` of a dynamic module's TypeDef, which has no Event rows, then of
            // its compiled base's, through `GetEvents` of a dynamic type deriving from a class with
            // events. Dynamic-code switch overridden to true like its siblings; measured to exit 0
            // on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderInheritedEvents.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
