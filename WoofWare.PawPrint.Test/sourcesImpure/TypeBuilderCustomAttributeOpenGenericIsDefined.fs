namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderCustomAttributeOpenGenericIsDefined.cs`.
[<ImpureGuests>]
module TypeBuilderCustomAttributeOpenGenericIsDefined =

    let registrations () : ImpureRegistration list =
        [
            // An emitted attribute whose constructor is one of the open `GenAttribute<>`, which fails every read of
            // its owner's attributes (#2257). Dynamic-code switch overridden to true like its siblings; measured on
            // real .NET 10 and 11 to exit 0, and controls expecting the first read's exception unwrapped and the
            // last's wrapped exit 1 and 8 on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderCustomAttributeOpenGenericIsDefined.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
