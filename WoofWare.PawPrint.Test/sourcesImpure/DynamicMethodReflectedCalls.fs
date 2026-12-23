namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodReflectedCalls.cs`.
[<ImpureGuests>]
module DynamicMethodReflectedCalls =

    let registrations () : ImpureRegistration list =
        [
            // Dynamic methods whose `call` and `callvirt` name reflected methods, stored as a
            // bare RuntimeMethodHandle or as a GenericMethodInfo: dispatch, value-type and
            // generic receivers, the three refusals real .NET makes, and the expression
            // interpreter's three-parameter thunk. Dynamic-code switch overridden to true like
            // its siblings; verified by hand to exit 0 on real .NET.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodReflectedCalls.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
