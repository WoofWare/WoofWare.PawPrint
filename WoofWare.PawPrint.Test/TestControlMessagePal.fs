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
    /// as there can be.
    let private afterFirst (flavour : SimulatedUnixFlavour) (length : uint64) : int option =
        ControlMessagePal.next flavour UInt32.MaxValue 0 length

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

    /// Measured on the shim built by Microsoft, by Nix with glibc 2.44, and by
    /// Microsoft with musl. `PacketInformation.cs` checks where they agree.
    [<Test>]
    let ``Linux builds disagree only about a later message at or past the end of the buffer`` () : unit =
        let disputed = ControlMessagePal.isDisputed SimulatedUnixFlavour.Linux

        // The second message, at 24, is 28 bytes long, padded to 32.
        disputed 56u 24 28UL |> shouldEqual false
        disputed 56u 24 32UL |> shouldEqual false
        disputed 56u 24 16UL |> shouldEqual false

        for controlLength, length in
            [
                55u, 28UL
                40u, 28UL
                // Nothing but a header, which the buffer ends with.
                40u, 16UL
                56u, 33UL
                56u, 1000UL
                56u, UInt64.MaxValue
            ] do
            disputed controlLength 24 length |> shouldEqual true

            // Every build visits the first.
            disputed controlLength 0 length |> shouldEqual false

            ControlMessagePal.isDisputed SimulatedUnixFlavour.Darwin controlLength 24 length
            |> shouldEqual false

        // With no room for its header, no build does.
        ControlMessagePal.next SimulatedUnixFlavour.Linux 39u 0 24UL |> shouldEqual None

        ControlMessagePal.next SimulatedUnixFlavour.Linux 40u 0 24UL
        |> shouldEqual (Some 24)

    [<Test>]
    let ``a Linux length whose address arithmetic could wrap is refused by name`` () : unit =
        afterFirst SimulatedUnixFlavour.Linux (1UL <<< 62) |> shouldEqual None

        refusal SimulatedUnixFlavour.Linux ((1UL <<< 62) + 1UL)
        |> shouldContainText "could overflow"
