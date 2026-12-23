namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DispatchProxyEventInterface.cs`.
[<ImpureGuests>]
module DispatchProxyEventInterface =

    let registrations () : ImpureRegistration list =
        [
            // `DispatchProxy.Create` over an interface with an event of its own, extending an interface
            // with a second: `ProxyBuilder` defines an event on the proxy type for each. Dynamic-code
            // switch overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11 (a
            // control with check 3 inverted exits 3 on both).
            ImpureRegistration.runs
                { ImpureCase.make "DispatchProxyEventInterface.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
