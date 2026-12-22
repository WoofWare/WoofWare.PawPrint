namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `UnlinkAtFlagsPal` against each platform's `<fcntl.h>`. `AtCallsSeeded.cs`
/// holds the shim's own numbering to the shipped library.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestUnlinkAtFlagsPal =

    [<Test>]
    let ``the shim admits 0 and PAL_AT_REMOVEDIR alone`` () : unit =
        for platform, removeDirectory in
            [
                SimulatedUnixPlatform.linuxX64, 0x200
                SimulatedUnixPlatform.linuxArm64, 0x200
                SimulatedUnixPlatform.macOsArm64, 0x80
            ] do
            for flags in -0x10000 .. 0x10000 do
                let expected =
                    if flags = 0 then Some 0
                    elif flags = 1 then Some removeDirectory
                    else None

                (flags, UnlinkAtFlagsPal.decode platform flags) |> shouldEqual (flags, expected)
