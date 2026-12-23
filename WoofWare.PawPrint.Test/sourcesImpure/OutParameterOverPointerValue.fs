namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `OutParameterOverPointerValue.cs`.
[<ImpureGuests>]
module OutParameterOverPointerValue =

    /// `OutParameterOverPointerValue.cs` under `platform`: System.Native shims
    /// storing through out-parameters whose slots held pointer-derived values,
    /// each after failing on a closed descriptor or a refused argument. Every
    /// answer and every store is the C's on either kernel, so it is compared on
    /// every host.
    let private outParameterOverPointerValueCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "OutParameterOverPointerValue.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Always
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (outParameterOverPointerValueCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (outParameterOverPointerValueCase SimulatedUnixPlatform.macOsArm64)
        ]
