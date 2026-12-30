namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Runtime.InteropServices
open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `PrintFormat` against this host's own System.Native.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPrintFormat =

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_SNPrintF_1I")>]
    extern int private hostInteger(byte[] buffer, int size, byte[] format, int argument)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_SNPrintF_1S")>]
    extern int private hostText(byte[] buffer, int size, byte[] format, byte[] argument)

    let private hostFlavour () : SimulatedUnixFlavour =
        match HostPlatform.flavour () with
        | Some flavour -> flavour
        | None ->
            Assert.Ignore "PawPrint models no C library of this host's"
            failwith "unreachable"

    let private terminated (text : string) : byte array =
        Array.append (Encoding.UTF8.GetBytes text) [| 0uy |]

    /// The host's count, and its buffer of `size` bytes, each of which held 0xAA.
    let private host (size : int) (format : string) (argument : Choice<int, string>) : int * byte array =
        // One byte more than it is told of, so that a buffer of none can be passed.
        let buffer = Array.create (size + 1) 0xAAuy

        let count =
            match argument with
            | Choice1Of2 value -> hostInteger (buffer, size, terminated format, value)
            | Choice2Of2 text -> hostText (buffer, size, terminated format, terminated text)

        count, buffer

    let private format
        (flavour : SimulatedUnixFlavour)
        (format : string)
        (argument : PrintArgument)
        : Result<ImmutableArray<byte>, string>
        =
        PrintFormat.parse (ImmutableArray.CreateRange (Encoding.UTF8.GetBytes format))
        |> Result.bind (fun parsed -> PrintFormat.render flavour parsed argument)

    let private model
        (flavour : SimulatedUnixFlavour)
        (size : int)
        (text : string)
        (argument : Choice<int, string>)
        : int * byte array
        =
        let argument =
            match argument with
            | Choice1Of2 value -> PrintArgument.Integer value
            | Choice2Of2 text -> PrintArgument.Text (ImmutableArray.CreateRange (Encoding.UTF8.GetBytes text))

        match format flavour text argument with
        | Error refusal -> failwith $"%s{text}: %s{refusal}"
        | Ok text ->
            let stored = PrintFormat.stored size text

            text.Length, Array.append (Seq.toArray stored) (Array.create (size + 1 - stored.Length) 0xAAuy)

    let private flagSets : string list =
        [
            for bits in 0..31 ->
                "-+ #0"
                |> Seq.mapi (fun index flag -> if (bits >>> index) &&& 1 = 1 then string<char> flag else "")
                |> String.concat ""
        ]

    let private cases : (string * Choice<int, string>) list =
        [
            for flags in flagSets do
                for width in [ "" ; "1" ; "2" ; "7" ; "12" ] do
                    for precision in [ "" ; "." ; ".0" ; ".1" ; ".3" ; ".9" ] do
                        for specifier in [ "d" ; "i" ; "u" ; "o" ; "x" ; "X" ] do
                            for value in [ 0 ; 1 ; -1 ; 7 ; 8 ; 255 ; -255 ; 12345 ; Int32.MaxValue ; Int32.MinValue ] do
                                $"%%%s{flags}%s{width}%s{precision}%s{specifier}", Choice1Of2 value

                        for text in [ "" ; "a" ; "hello" ; "héllo" ] do
                            $"%%%s{flags}%s{width}%s{precision}s", Choice2Of2 text
        ]

    [<Test>]
    let ``every flag, width and precision formats as this host's does`` () : unit =
        let flavour = hostFlavour ()

        let differing =
            cases
            |> List.filter (fun (format, argument) -> model flavour 64 format argument <> host 64 format argument)

        cases.Length |> shouldEqual 61440
        differing |> List.truncate 10 |> shouldEqual []

    /// Measured on Darwin 27.3 and on Linux with glibc 2.41 and musl 1.2.5, which agreed about every other
    /// one of `cases`.
    [<Test>]
    let ``the flavours differ in the zero flag of a string alone`` () : unit =
        for format, argument in cases do
            let darwin = model SimulatedUnixFlavour.Darwin 64 format argument
            let linux = model SimulatedUnixFlavour.Linux 64 format argument

            if darwin <> linux then
                format.EndsWith 's' |> shouldEqual true
                (format.TrimEnd 's').Contains '0' |> shouldEqual true

        let written (flavour : SimulatedUnixFlavour) : string =
            Encoding.UTF8.GetString (snd (model flavour 9 "%07s" (Choice2Of2 "ab")), 0, 7)

        written SimulatedUnixFlavour.Darwin |> shouldEqual "00000ab"
        written SimulatedUnixFlavour.Linux |> shouldEqual "     ab"

    [<Test>]
    let ``text around a conversion, and a buffer too short, are as this host's`` () : unit =
        let flavour = hostFlavour ()

        for format, argument in
            [
                "\027[%dm", Choice1Of2 31
                "100%% of %03d%%", Choice1Of2 7
                "no conversion", Choice1Of2 7
                "", Choice2Of2 "unused"
                "<%-6s|>", Choice2Of2 "héllo"
            ] do
            for size in 0..20 do
                (format, size, model flavour size format argument)
                |> shouldEqual (format, size, host size format argument)

    [<Test>]
    let ``what the call passes no argument for is refused`` () : unit =
        let refusal (text : string) (argument : PrintArgument) : string =
            match format SimulatedUnixFlavour.Linux text argument with
            | Error refusal -> refusal
            | Ok formatted -> failwith $"%s{text}: %A{formatted}"

        let integer = PrintArgument.Integer 1
        let text = PrintArgument.Text ImmutableArray.Empty

        refusal "%d %d" integer |> shouldContainText "a second conversion"
        refusal "%s" integer |> shouldContainText "converts a string"
        refusal "%d" text |> shouldContainText "converts an integer"

        for format in [ "%" ; "%5" ; "%c" ; "%n" ; "%ld" ; "%*d" ; "%f" ; "%1$d" ] do
            refusal format integer |> shouldContainText "a conversion that is not"

        for format in [ "%65536d" ; "%.65536d" ; "%99999999999999d" ] do
            refusal format integer |> shouldContainText "more than 65535"
