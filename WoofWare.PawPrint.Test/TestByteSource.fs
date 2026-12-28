namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestByteSource =

    [<Test>]
    let ``reads the bytes asked for, and refuses to read any others`` () : unit =
        let genCase =
            gen {
                let! data = Gen.arrayOf (Gen.choose (0, 255) |> Gen.map byte<int>)
                let! position = Gen.choose (-2, data.Length + 2)
                let! count = Gen.choose (-2, data.Length + 2)
                return data, position, count
            }

        let property (cover : bool -> unit) (data : byte[], position : int, count : int) : unit =
            let source = ByteSource.ofImmutableArray (ImmutableArray.CreateRange data)
            source.Length |> shouldEqual (uint64<int> data.Length)
            let isThere = position >= 0 && count > 0 && position + count <= data.Length
            cover isThere

            if isThere then
                source.Read (int64<int> position) count
                |> Seq.toArray
                |> shouldEqual (Array.sub data position count)
            else
                Assert.Throws<ArgumentException> (fun () ->
                    source.Read (int64<int> position) count |> ignore<ImmutableArray<byte>>
                )
                |> ignore<ArgumentException>

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 1000) (Arb.fromGen genCase) property

        coverage.Count true |> shouldBeGreaterThan 100
        coverage.Count false |> shouldBeGreaterThan 100

    /// A guest may say that there is as much as a `size_t` can.
    [<Test>]
    let ``a source may be longer than anything that can be read`` () : unit =
        let source =
            ByteSource.create UInt64.MaxValue (fun _ count -> ImmutableArray.CreateRange (Array.zeroCreate<byte> count))

        (source.Read (Int64.MaxValue - 1L) 5).Length |> shouldEqual 5

    [<Test>]
    let ``a reader that gives another number of bytes is refused`` () : unit =
        for given in [ 0 ; 2 ; 4 ] do
            let source =
                ByteSource.create 10UL (fun _ _ -> ImmutableArray.CreateRange (Array.zeroCreate<byte> given))

            let exc =
                Assert.Throws<Exception> (fun () -> source.Read 0L 3 |> ignore<ImmutableArray<byte>>)

            exc.Message |> shouldContainText $"its reader gave %d{given}"

    [<Test>]
    let ``zlib is given no more than it can count`` () : unit =
        let ofLength (length : uint64) : ByteSource =
            ByteSource.create length (fun _ count -> ImmutableArray.CreateRange (Array.zeroCreate<byte> count))

        let parameters =
            match
                DeflateParameters.create
                    HostZlib.version
                    {
                        Format = DeflateFormat.Raw
                        Level = 0
                        Strategy = DeflateStrategy.Default
                        Window = WindowBits.largest
                        MemoryLevel = 8
                    }
            with
            | Ok parameters -> parameters
            | Error error -> failwith $"%O{error}"

        let deflate (length : uint64) : int64 =
            (Deflate.start DeflateBuild.Unix parameters
             |> Deflate.run DeflateFlush.NoFlush (ofLength length) 10u)
                .Consumed

        let inflate (length : uint64) : int64 =
            (Inflate.start HostZlib.version (InflateFormat.Raw WindowBits.largest)
             |> Inflate.run false (ofLength length) 10u)
                .Consumed

        let most = uint64<uint32> UInt32.MaxValue

        for run in [ deflate ; inflate ] do
            run most |> shouldBeGreaterThan 0L

            Assert.Throws<ArgumentException> (fun () -> run (most + 1UL) |> ignore<int64>)
            |> ignore<ArgumentException>
