namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `GetCwdUnreadable.cs`, on both flavours.
[<ImpureGuests>]
module GetCwdUnreadable =

    let private getCwdUnreadableCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let directory (mode : int) (name : string) (held : Map<DirectoryEntryName, SeedEntry>) =
            Map.ofList
                [
                    DirectoryEntryName.parseOrFail "test seed" name,
                    SeedEntry.Directory (held, PermissionBits.parseOrFail "test seed" mode, None)
                ]

        { ImpureCase.make "GetCwdUnreadable.cs" OraclePolicy.Never with
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    CurrentDirectory = AbsoluteUnixPath.parseOrFail "test" "/g/p/c"
                    FileSystem = Map.empty |> directory 0o311 "c" |> directory 0o755 "p" |> directory 0o755 "g"
                }
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (getCwdUnreadableCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (getCwdUnreadableCase SimulatedUnixPlatform.macOsArm64)
        ]
