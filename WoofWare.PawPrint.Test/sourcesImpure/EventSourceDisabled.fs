namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `EventSourceDisabled.cs`.
[<ImpureGuests>]
module EventSourceDisabled =

    let registrations () : ImpureRegistration list =
        [
            // The motivating case for host-seeded AppContext: a BCL feature switch,
            // declared in `runtimeconfig.json` and latched by `EventSource` on first
            // read. Impure for the same reason as
            // `AppContextConfigProperties.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "EventSourceDisabled.cs" OraclePolicy.Never with
                    AppContext =
                        AppContextProperties.ofMap (
                            Map.ofList [ "System.Diagnostics.Tracing.EventSource.IsSupported", "false" ]
                        )
                }
        ]
