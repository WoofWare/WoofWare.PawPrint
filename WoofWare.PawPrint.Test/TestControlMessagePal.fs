namespace WoofWare.PawPrint.Test

open System
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// The refusals of `ControlMessagePal`, which no guest can compare with the real
/// shim. `PacketInformation.cs` checks its answers.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestControlMessagePal =

    let private flavours : SimulatedUnixFlavour list =
        [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ]

    /// Where the message after a first one of `length` bytes is, in as long a buffer
    /// as there can be, whose later messages say they are 16 bytes long.
    let private afterFirst (flavour : SimulatedUnixFlavour) (length : uint64) : int option =
        ControlMessagePal.next flavour UInt32.MaxValue (fun _ -> 16UL) 0 length

    let private refusal (flavour : SimulatedUnixFlavour) (length : uint64) : string =
        Assert.Throws<Exception>(fun () -> afterFirst flavour length |> ignore<int option>).Message

    [<TestCaseSource(nameof flavours)>]
    let ``a message past the offsets PawPrint can read at is refused by name`` (flavour : SimulatedUnixFlavour) : unit =
        // The last offset that is both representable and aligned on each flavour.
        afterFirst flavour 0x7FFFFFF8UL |> shouldEqual (Some 0x7FFFFFF8)

        let message = refusal flavour 0x80000000UL
        message |> shouldContainText "says it is 2147483648 bytes long"
        message |> shouldContainText "offsets of at most 2147483647"

    [<Test>]
    let ``a Linux length whose address arithmetic could wrap is refused by name`` () : unit =
        afterFirst SimulatedUnixFlavour.Linux (1UL <<< 62) |> shouldEqual None

        refusal SimulatedUnixFlavour.Linux ((1UL <<< 62) + 1UL)
        |> shouldContainText "could overflow"
