namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Text
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What the two C libraries do about a temporary name that is taken. A guest cannot see it for
/// certain on real .NET, where the names are random, so `TempNamesRaw.cs` covers the rest.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestTempName =

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 100

    let private darwinLetters : string =
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"

    let private kernelOn (platform : SimulatedUnixPlatform) (seed : uint64) : EmulatedKernel =
        EmulatedKernel.image platform StandardStreamsConfig.piped
        |> KernelImage.mapMachine (UnixBootImage.withEntropySeed seed)
        |> EmulatedKernel.boot

    let private template (s : string) : ImmutableArray<byte> =
        ImmutableArray.CreateRange (Encoding.ASCII.GetBytes s)

    let private mkstemps
        (name : string)
        (suffix : int)
        (kernel : EmulatedKernel)
        : TempNameAnswer<int> * EmulatedKernel
        =
        TempName.mkstemps "test" "" kernel.Leader (template name) suffix kernel

    let private mkdtemp (name : string) (kernel : EmulatedKernel) : TempNameAnswer<unit> * EmulatedKernel =
        TempName.mkdtemp "test" "" kernel.Leader (template name) kernel

    let private written (answer : TempNameAnswer<'a>) : string =
        Encoding.ASCII.GetString (Seq.toArray answer.Written)

    let private path (name : string) : PathArgumentBytes =
        match UnixByteString.ofString name with
        | Ok bytes -> PathArgumentBytes.Bytes bytes
        | Error defect -> failwith $"%s{name}: %A{defect}"

    /// Take `name`, so that a later call which tries it finds it there.
    let private taken (name : string) (kernel : EmulatedKernel) : EmulatedKernel =
        match UnixNamespace.mkdir (kernel.Caller kernel.Leader) (path name) 0o700 kernel.System with
        | SyscallAnswer.Completed _, system -> EmulatedKernel.withUnix system kernel
        | SyscallAnswer.Failed error, _ -> failwith $"mkdir %s{name}: %O{error}"

    let private failed (answer : TempNameAnswer<'a>) : UnixError option =
        match answer.Ending with
        | TempNameEnding.Made _ -> None
        | TempNameEnding.Failed error -> Some error

    let private errnoAfterSuccess (answer : TempNameAnswer<'a>) : UnixError option =
        match answer.Ending with
        | TempNameEnding.Made (_, errno) -> errno
        | TempNameEnding.Failed error -> failwith $"expected success, got %O{error}"

    /// The digits glibc takes from each draw, in the order it uses them.
    let private glibcDigits (count : int) (kernel : EmulatedKernel) : string =
        let letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"

        let rec go (digits : string) (kernel : EmulatedKernel) : string =
            if digits.Length >= count then
                digits.Substring (0, count)
            else

            let bytes, kernel =
                LinuxGetRandom.fill "test" kernel.Leader 8 GetRandomFlags.NonBlock kernel

            let value = Numerics.BigInteger (BitConverter.ToUInt64 (Seq.toArray bytes, 0))
            let fair = Numerics.BigInteger.Pow (Numerics.BigInteger 62, 10)

            // The highest multiple of 62^10 a 64-bit number reaches.
            if value >= Numerics.BigInteger UInt64.MaxValue / fair * fair then
                go digits kernel
            else

            let digit (i : int) : char =
                letters.[int (value / Numerics.BigInteger.Pow (Numerics.BigInteger 62, i) % Numerics.BigInteger 62)]

            go (digits + String.init 10 (digit >> string<char>)) kernel

        go "" kernel

    [<Test>]
    let ``glibc tries fresh digits after names that are taken, and leaves errno alone`` () : unit =
        let property (seed : uint64) (collisions : int) : unit =
            let kernel = kernelOn SimulatedUnixPlatform.linuxX64 seed

            let names =
                glibcDigits (6 * (collisions + 1)) kernel
                |> Seq.chunkBySize 6
                |> Seq.map System.String
                |> Seq.toList

            let kernel =
                (kernel, List.take collisions names)
                ||> List.fold (fun kernel name -> taken $"t%s{name}.x" kernel)

            let answer, _ = mkstemps "tXXXXXX.x" 2 kernel
            answer.WrittenAt |> shouldEqual 1
            written answer |> shouldEqual names.[collisions]
            errnoAfterSuccess answer |> shouldEqual None

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (Gen.zip (ArbMap.defaults |> ArbMap.generate<uint64>) (Gen.choose (0, 5))))
                (fun (seed, collisions) -> property seed collisions)
        )

    [<Test>]
    let ``Darwin tries the next name after one that is taken, and leaves EEXIST in errno`` () : unit =
        let property (seed : uint64) (collisions : int) : unit =
            let kernel = kernelOn SimulatedUnixPlatform.macOsArm64 seed
            let first = written (fst (mkdtemp "tXXXXXX" kernel))

            // Only the first letter moves in so few tries, and it wraps from the last to the first.
            let nameAfter (tries : int) : string =
                let place = (darwinLetters.IndexOf first.[0] + tries) % 62
                string<char> darwinLetters.[place] + first.Substring 1

            let kernel =
                (kernel, [ 0 .. collisions - 1 ])
                ||> List.fold (fun kernel tries -> taken ("t" + nameAfter tries) kernel)

            let answer, _ = mkdtemp "tXXXXXX" kernel
            answer.WrittenAt |> shouldEqual 1
            written answer |> shouldEqual (nameAfter collisions)

            errnoAfterSuccess answer
            |> shouldEqual (if collisions = 0 then None else Some UnixError.EEXIST)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (Gen.zip (ArbMap.defaults |> ArbMap.generate<uint64>) (Gen.choose (0, 61))))
                (fun (seed, collisions) -> property seed collisions)
        )

    [<Test>]
    let ``Darwin finds the one free name of every one there is, and then answers EEXIST`` () : unit =
        let every =
            [
                for a in darwinLetters do
                    for b in darwinLetters do
                        yield $"%c{a}%c{b}"
            ]

        let free = "Qz"

        let kernel =
            (kernelOn SimulatedUnixPlatform.macOsArm64 3UL, every)
            ||> List.fold (fun kernel name -> if name = free then kernel else taken $"t%s{name}" kernel)

        let found, kernel = mkdtemp "tXX" kernel
        written found |> shouldEqual free

        let none, _ = mkdtemp "tXX" kernel
        failed none |> shouldEqual (Some UnixError.EEXIST)
        (List.contains (written none) every) |> shouldEqual true
