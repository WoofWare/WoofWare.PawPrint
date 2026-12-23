namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DispatchProxyInternalInterface.cs`.
[<ImpureGuests>]
module DispatchProxyInternalInterface =

    let registrations () : ImpureRegistration list =
        [
            // `DispatchProxy.Create` over an internal interface, which applies `IgnoresAccessChecksToAttribute` to
            // the proxy's assembly; check 4 reads it. Dynamic-code switch overridden to true like its siblings;
            // measured on real .NET 10 and 11 to exit 0, and a control with the interface made public exits 4 on both.
            ImpureRegistration.runs
                { ImpureCase.make "DispatchProxyInternalInterface.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
