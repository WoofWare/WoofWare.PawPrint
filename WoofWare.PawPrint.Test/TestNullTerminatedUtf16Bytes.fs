namespace WoofWare.PawPrint.Test

open System
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `NativeCall.nullTerminatedUtf16Bytes` builds what a guest reads through a `char*`. The guest
/// dereferences code units, it does not decode text, so the bytes must be the string's own code
/// units whether or not they are well-formed UTF-16.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNullTerminatedUtf16Bytes =

    /// Something a string holds that an encoder treats differently from a copy, or that a reader of
    /// a `char*` treats differently from a reader of a counted string.
    [<RequireQualifiedAccess>]
    type private Feature =
        | Empty
        /// A high surrogate followed by a code unit that is not a low surrogate.
        | UnpairedHighSurrogate
        /// A high surrogate that is the last code unit.
        | TrailingHighSurrogate
        /// A low surrogate that no high surrogate precedes.
        | UnpairedLowSurrogate
        | SurrogatePair
        | Nul
        /// A code unit outside the surrogates whose high byte is not zero.
        | HighByteSet

    let private features (s : string) : Feature list =
        [
            if s.Length = 0 then
                yield Feature.Empty

            for i in 0 .. s.Length - 1 do
                let c = s.[i]

                if Char.IsHighSurrogate c then
                    if i + 1 = s.Length then
                        yield Feature.TrailingHighSurrogate
                    elif Char.IsLowSurrogate s.[i + 1] then
                        yield Feature.SurrogatePair
                    else
                        yield Feature.UnpairedHighSurrogate
                elif Char.IsLowSurrogate c then
                    if i = 0 || not (Char.IsHighSurrogate s.[i - 1]) then
                        yield Feature.UnpairedLowSurrogate
                elif c = char 0 then
                    yield Feature.Nul
                elif int c > 0xFF then
                    yield Feature.HighByteSet
        ]
        |> List.distinct

    /// Strings of UTF-16 code units chosen one at a time, so that a surrogate meets its other half
    /// only by chance: most of the surrogates generated are unpaired.
    let private genCodeUnits : Gen<string> =
        Gen.frequency
            [
                4, Gen.elements [ 'a' ; char 0 ; 'é' ; '日' ; char 0xFFFF ]
                2, Gen.choose (0xD800, 0xDBFF) |> Gen.map char
                2, Gen.choose (0xDC00, 0xDFFF) |> Gen.map char
                1, Gen.choose (0, 0xFFFF) |> Gen.map char
            ]
        |> Gen.listOf
        |> Gen.map (fun chars -> System.String (Array.ofList chars))

    /// Each code unit as its low byte then its high byte, then a NUL code unit.
    let private model (s : string) : byte list =
        [
            for c in s do
                yield byte (int c % 256)
                yield byte (int c / 256)

            yield 0uy
            yield 0uy
        ]

    [<Test>]
    let ``the bytes are every code unit, little-endian, then a NUL code unit`` () : unit =
        let property (cover : Feature -> unit) (s : string) : unit =
            for feature in features s do
                cover feature

            NativeCall.nullTerminatedUtf16Bytes s |> List.ofArray |> shouldEqual (model s)

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 2000) (Arb.fromGen genCodeUnits) property

        for feature in
            [
                Feature.Empty
                Feature.UnpairedHighSurrogate
                Feature.TrailingHighSurrogate
                Feature.UnpairedLowSurrogate
                Feature.SurrogatePair
                Feature.Nul
                Feature.HighByteSet
            ] do
            coverage.Count feature |> shouldBeGreaterThan 20

    [<Test>]
    let ``an unpaired surrogate is copied as its own code unit`` () : unit =
        NativeCall.nullTerminatedUtf16Bytes (System.String [| 'a' ; char 0xD800 ; char 0xDC00 ; char 0xDC00 |])
        |> shouldEqual
            [|
                0x61uy
                0x00uy
                0x00uy
                0xD8uy
                0x00uy
                0xDCuy
                0x00uy
                0xDCuy
                0x00uy
                0x00uy
            |]
