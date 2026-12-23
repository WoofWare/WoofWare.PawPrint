namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketAddressDarwinBytes.cs` and `SocketAddressLinuxBytes.cs`.
[<ImpureGuests>]
module SocketAddressBytes =

    let registrations () : ImpureRegistration list =
        [
            // The bytes `SocketAddressPal` lays a `sockaddr_in` and
            // `sockaddr_in6` out in, under the Linux flavour. Not
            // differential: the family field is two bytes at offset 0 here
            // and one byte at offset 1 on Darwin, so no claim about these
            // bytes holds on both. `SocketAddressRoundTrip.cs` carries what
            // does.
            //
            // Compared: the byte layout of a sockaddr is the shim's, and the shim on a
            // Linux host is the one this file describes.
            ImpureRegistration.runs (
                ImpureCase.make "SocketAddressLinuxBytes.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour
            )
            // The same rows under Darwin, where `sa_len` occupies byte 0 and
            // `AF_INET6` is 30. Configured as macOS for the same reason
            // `SocketCreateDarwin.cs` is; the pair is what makes the flavour
            // split load-bearing in both directions rather than only pinning
            // the default.
            //
            // Compared, as its Linux sibling is.
            ImpureRegistration.runs
                { ImpureCase.make "SocketAddressDarwinBytes.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
