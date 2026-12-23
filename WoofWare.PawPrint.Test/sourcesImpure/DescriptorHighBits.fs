namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `DescriptorHighBits.cs`.
[<ImpureGuests>]
module DescriptorHighBits =

    let registrations () : ImpureRegistration list =
        [
            // A descriptor argument with bits set above its low 32, which
            // the shim truncates to `int`. Compared on every host: the
            // truncation is the shim's, and the descriptor flags the guest
            // reads are the same on both kernels.
            ImpureRegistration.runs (ImpureCase.make "DescriptorHighBits.cs" OraclePolicy.Always)
            // The same program under Darwin.
            ImpureRegistration.runs
                { ImpureCase.make "DescriptorHighBits.cs" OraclePolicy.Always with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
