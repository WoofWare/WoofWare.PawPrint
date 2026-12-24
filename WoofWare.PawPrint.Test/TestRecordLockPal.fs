namespace WoofWare.PawPrint.Test

open System
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `RecordLockPal.toPlatform` against `F_RDLCK`, `F_WRLCK` and `F_UNLCK` as a C program printed them
/// on Darwin 27.3, and as Linux's <asm-generic/fcntl.h> has them.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRecordLockPal =

    [<Test>]
    let ``each lock type is the platform's own number for it`` () : unit =
        let answers (flavour : SimulatedUnixFlavour) : int16 list =
            [ 0s ; 1s ; 2s ] |> List.map (RecordLockPal.toPlatform flavour)

        answers SimulatedUnixFlavour.Linux |> shouldEqual [ 0s ; 1s ; 2s ]
        answers SimulatedUnixFlavour.Darwin |> shouldEqual [ 1s ; 3s ; 2s ]

    [<Test>]
    let ``any other type unlocks`` () : unit =
        for flavour in [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ] do
            let unlock = RecordLockPal.toPlatform flavour 2s

            for palType in [ Int16.MinValue ; -1s ; 3s ; 7s ; Int16.MaxValue ] do
                (flavour, palType, RecordLockPal.toPlatform flavour palType)
                |> shouldEqual (flavour, palType, unlock)
