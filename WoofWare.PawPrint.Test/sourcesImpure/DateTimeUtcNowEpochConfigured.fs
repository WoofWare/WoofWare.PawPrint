namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `DateTimeUtcNowEpochConfigured.cs`.
[<ImpureGuests>]
module DateTimeUtcNowEpochConfigured =

    let registrations () : ImpureRegistration list =
        [
            // Same guest observation, but with the host moving the boot
            // instant to 2023-11-14T00:00:00Z. Covers the whole chain
            // (`KernelConfig.WallClockEpochMs` -> `withWallClockEpochMs` ->
            // `systemTimeAsTicks` -> `SystemNative_GetSystemTimeAsTicks`),
            // where `TestSystemTimeAsTicks` covers the tick arithmetic
            // itself.
            ImpureRegistration.runs
                { ImpureCase.make "DateTimeUtcNowEpochConfigured.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            WallClockEpochMs = 1_699_920_000_000L
                        }
                }
        ]
