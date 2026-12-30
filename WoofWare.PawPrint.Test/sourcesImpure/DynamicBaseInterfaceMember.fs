namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicBaseInterfaceMember.cs`.
[<ImpureGuests>]
module DynamicBaseInterfaceMember =

    let registrations () : ImpureRegistration list =
        [
            // C# `dynamic` calling a method that the receiver's static interface type has only through
            // a base interface. The binder looks the member up on the interface's definition, so this is
            // the guest whose outcome depends on the interfaces a definition answers, and on the fields
            // of those open constructions, which reflection asks for on the way.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicBaseInterfaceMember.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
