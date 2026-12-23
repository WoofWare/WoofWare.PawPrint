namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicBaseInterfaceMember.cs`.
[<ImpureGuests>]
module DynamicBaseInterfaceMember =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """C# `dynamic` calling, with a dynamic argument, a method that the receiver's static interface type has only through a base interface (`ICollection<T>.Contains` on an `IList<int>` holding an `int[]`; a user `IBase<T>.Get`, implemented explicitly, on an `IDerived<int>`), so that neither binds by looking on the run-time class. The binder looks the member up on the interface's definition, whose interfaces are open constructions since #2309, and reflection asks each for its fields: "TODO: open constructed types are not handled at Native/NativeRuntimeTypeQCall.fs" (`RuntimeTypeHandle.GetFields`, #2348; measured on .NET 10's and 11's CoreLib). Nothing past that stop has been measured. When this passes, it must be shown to fail with a definition's interfaces answered empty, as `DynamicMemberAccess.cs`'s inference check does. Verified to exit 0 on real .NET 10 and 11."""
                { ImpureCase.make "DynamicBaseInterfaceMember.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
