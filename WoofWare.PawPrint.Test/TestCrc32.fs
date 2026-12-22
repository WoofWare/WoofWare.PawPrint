namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Runtime.InteropServices
open System.Text
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `Crc32` against the `CompressionNative_Crc32` of the framework this test process runs on.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCrc32 =

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Crc32")>]
    extern uint32 private hostCrc32(uint32 crc, byte[] buffer, int len)

    /// The host's answer. An empty array marshals as a non-null pointer, so this never asks about a
    /// null buffer.
    let private oracle (crc : uint32) (bytes : byte[]) : uint32 = hostCrc32 (crc, bytes, bytes.Length)

    /// "123456789" is the check value every catalogue of CRCs gives for CRC-32/ISO-HDLC.
    [<TestCase("", 0u)>]
    [<TestCase("123456789", 0xCBF43926u)>]
    [<TestCase("The quick brown fox jumps over the lazy dog", 0x414FA339u)>]
    let ``known answers`` (message : string, expected : uint32) : unit =
        let bytes = Encoding.ASCII.GetBytes message
        Crc32.update (ImmutableArray.CreateRange bytes) 0u |> shouldEqual expected
        oracle 0u bytes |> shouldEqual expected

    /// Lengths reach past every width at which zlib-ng changes algorithm (16 bytes for its
    /// carry-less multiply, some hundreds for its braided loop).
    let private genBytes : Gen<byte[]> =
        gen {
            let! length = Gen.frequency [ 3, Gen.choose (0, 40) ; 2, Gen.choose (0, 3000) ]
            return! Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)
        }

    let private genCrc : Gen<uint32> =
        Gen.frequency
            [
                1, Gen.elements [ 0u ; 1u ; 0x80000000u ; UInt32.MaxValue ]
                3, Gen.choose64 (0L, int64 UInt32.MaxValue) |> Gen.map uint32
            ]

    [<Test>]
    let ``update agrees with the host from any running value`` () : unit =
        let property (crc : uint32, bytes : byte[]) : unit =
            Crc32.update (ImmutableArray.CreateRange bytes) crc
            |> shouldEqual (oracle crc bytes)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 1000,
            Prop.forAll (Arb.fromGen (Gen.zip genCrc genBytes)) property
        )

    [<Test>]
    let ``updating in two pieces is updating by their concatenation`` () : unit =
        let property (crc : uint32, (first : byte[], second : byte[])) : unit =
            Crc32.update (ImmutableArray.CreateRange first) crc
            |> Crc32.update (ImmutableArray.CreateRange second)
            |> shouldEqual (Crc32.update (ImmutableArray.CreateRange (Array.append first second)) crc)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 300,
            Prop.forAll (Arb.fromGen (Gen.zip genCrc (Gen.zip genBytes genBytes))) property
        )
