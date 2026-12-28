namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `CompressionVersions` against the pinned source of each runtime.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCompressionVersions =

    /// The version of `library` in the runtime's tree, or `None` if it has none.
    let private vendored (runtime : EmulatedRuntime) (library : string) : string option =
        let external =
            Path.Combine (FrameworkUnderTest.requireRuntimeSourceOf runtime, "src", "native", "external")

        // Without this, a tree that is not there would seem to have no libraries.
        Directory.Exists external |> shouldEqual true
        let path = Path.Combine (external, $"%s{library}-version.txt")

        if File.Exists path then
            (File.ReadLines path |> Seq.head).TrimStart 'v' |> Some
        else
            Directory.Exists (Path.Combine (external, library)) |> shouldEqual false
            None

    let runtimes : EmulatedRuntime list = EmulatedRuntime.supported

    [<TestCaseSource(nameof runtimes)>]
    let ``each runtime is given the libraries that its source has`` (runtime : EmulatedRuntime) : unit =
        match CompressionVersions.zlib runtime with
        | ZlibVersion.ZlibNg_2_2_5 -> "2.2.5"
        |> Some
        |> shouldEqual (vendored runtime "zlib-ng")

        match CompressionVersions.brotli runtime with
        | BrotliVersion.Brotli_1_1_0 -> "1.1.0"
        |> Some
        |> shouldEqual (vendored runtime "brotli")

        CompressionVersions.zstandard runtime
        |> Option.map (fun version ->
            match version with
            | ZstandardVersion.Zstandard_1_5_7 -> "1.5.7"
        )
        |> shouldEqual (vendored runtime "zstd")
