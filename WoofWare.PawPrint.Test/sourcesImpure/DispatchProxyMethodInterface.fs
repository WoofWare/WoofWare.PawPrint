namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DispatchProxyMethodInterface.cs`.
[<ImpureGuests>]
module DispatchProxyMethodInterface =

    let registrations () : ImpureRegistration list =
        [
            // `DispatchProxy.Create` over an interface with methods only: `ProxyBuilder` asks the
            // interface's events, of which there are none, then emits the proxy type. Dynamic-code
            // switch overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DispatchProxyMethodInterface.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
