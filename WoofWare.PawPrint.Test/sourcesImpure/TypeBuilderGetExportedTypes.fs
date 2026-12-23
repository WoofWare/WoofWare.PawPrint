namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderGetExportedTypes.cs`.
[<ImpureGuests>]
module TypeBuilderGetExportedTypes =

    let registrations () : ImpureRegistration list =
        [
            // `AssemblyNative_GetExportedTypes` on a dynamic assembly, through a created type's
            // `Assembly`, with a type defined and never created, which the QCall must not load.
            // Dynamic-code switch overridden to true like its siblings; verified by hand to exit
            // 0 on real .NET 10 and 11, and a control making the uncreated type public throws
            // `TypeLoadException` on both.
            ImpureRegistration.runs
                { ImpureCase.make "TypeBuilderGetExportedTypes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
