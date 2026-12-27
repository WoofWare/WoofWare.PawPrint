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
    let ``a message too far in for PawPrint to read all of it is refused by name``
        (flavour : SimulatedUnixFlavour)
        : unit
        =
        let furthest = ControlMessagePal.furthest flavour

        // Its header and an `in6_pktinfo` are the most that is read of a message.
        int64 furthest + int64 (ControlMessagePal.headerSize flavour) + 20L
        |> shouldEqual (int64 Int32.MaxValue)

        let alignment = 8
        let last = furthest / alignment * alignment
        afterFirst flavour (uint64 last) |> shouldEqual (Some last)

        for length in [ uint64 (last + alignment) ; 0x7FFFFFF8UL ; 0x80000000UL ] do
            let message = refusal flavour length
            message |> shouldContainText $"says it is %d{length} bytes long"
            message |> shouldContainText $"none further than %d{furthest} bytes"

    [<Test>]
    let ``a Linux length whose address arithmetic could wrap is refused by name`` () : unit =
        afterFirst SimulatedUnixFlavour.Linux (1UL <<< 62) |> shouldEqual None

        refusal SimulatedUnixFlavour.Linux ((1UL <<< 62) + 1UL)
        |> shouldContainText "could overflow"
