namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open Microsoft.CodeAnalysis
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAssemblyReadCache =
    let private readAssembly
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (path : string)
        : DumpedAssembly
        =
        global.WoofWare.PawPrint.AssemblyApi.readFile loggerFactory path

    let private compileDll (assemblyName : string) : byte[] =
        Roslyn.compileAssembly
            assemblyName
            OutputKind.DynamicallyLinkedLibrary
            []
            [ "public static class C { public static int Value() => 1; }" ]

    [<Test>]
    let ``readFile reuses cached parse for repeated files`` () : unit =
        let corelibPath = HostImage.coreLibPath
        let _, firstLoggerFactory = LoggerFactory.makeTest ()
        let _, secondLoggerFactory = LoggerFactory.makeTest ()

        let first = readAssembly firstLoggerFactory corelibPath
        let second = readAssembly secondLoggerFactory corelibPath

        first.Name.FullName |> shouldEqual second.Name.FullName
        Object.ReferenceEquals (first.PeReader, second.PeReader) |> shouldEqual true

    [<Test>]
    let ``readFile gives cache hits the caller's logger`` () : unit =
        let corelibPath = HostImage.coreLibPath
        let firstLogs, firstLoggerFactory = LoggerFactory.makeTest ()
        let secondLogs, secondLoggerFactory = LoggerFactory.makeTest ()

        let first = readAssembly firstLoggerFactory corelibPath
        let second = readAssembly secondLoggerFactory corelibPath

        first.Logger.LogInformation "first cached assembly logger"
        second.Logger.LogInformation "second cached assembly logger"

        let firstMessages = firstLogs () |> List.map (fun line -> line.Message)
        let secondMessages = secondLogs () |> List.map (fun line -> line.Message)

        firstMessages
        |> List.contains "first cached assembly logger"
        |> shouldEqual true

        firstMessages
        |> List.contains "second cached assembly logger"
        |> shouldEqual false

        secondMessages
        |> List.contains "first cached assembly logger"
        |> shouldEqual false

        secondMessages
        |> List.contains "second cached assembly logger"
        |> shouldEqual true

    [<Test>]
    let ``disposing a readFile result does not poison the cache`` () : unit =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        let first = readAssembly loggerFactory corelibPath

        (first :> IDisposable).Dispose ()

        let second = readAssembly loggerFactory corelibPath

        second.Name.FullName |> shouldEqual first.Name.FullName
        second.PeReader.GetMetadata().Length > 0 |> shouldEqual true

    [<Test>]
    let ``read does not cache non-file streams by original path`` () : unit =
        let firstBytes = compileDll "AssemblyReadCacheMemoryFirst"
        let secondBytes = compileDll "AssemblyReadCacheMemorySecond"
        let _, loggerFactory = LoggerFactory.makeTest ()

        use firstStream = new MemoryStream (firstBytes)
        use secondStream = new MemoryStream (secondBytes)

        let first =
            global.WoofWare.PawPrint.AssemblyApi.read loggerFactory (Some "same-original-path.dll") firstStream

        let second =
            global.WoofWare.PawPrint.AssemblyApi.read loggerFactory (Some "same-original-path.dll") secondStream

        first.Name.Name |> shouldEqual "AssemblyReadCacheMemoryFirst"
        second.Name.Name |> shouldEqual "AssemblyReadCacheMemorySecond"
        Object.ReferenceEquals (first.PeReader, second.PeReader) |> shouldEqual false

    [<Test>]
    let ``read invalidates cached file when file changes`` () : unit =
        let suffix = Guid.NewGuid().ToString "N"

        let tempPath =
            Path.Combine (Path.GetTempPath (), $"PawPrintAssemblyCache-%s{suffix}.dll")

        let firstBytes = compileDll "AssemblyReadCacheFileFirst"
        let secondBytes = compileDll "AssemblyReadCacheFileSecond"
        let _, loggerFactory = LoggerFactory.makeTest ()

        try
            File.WriteAllBytes (tempPath, firstBytes)
            File.SetLastWriteTimeUtc (tempPath, DateTime.UtcNow.AddMinutes -2.0)
            let first = readAssembly loggerFactory tempPath

            File.WriteAllBytes (tempPath, secondBytes)
            File.SetLastWriteTimeUtc (tempPath, DateTime.UtcNow.AddMinutes 2.0)
            let second = readAssembly loggerFactory tempPath

            first.Name.Name |> shouldEqual "AssemblyReadCacheFileFirst"
            second.Name.Name |> shouldEqual "AssemblyReadCacheFileSecond"
            Object.ReferenceEquals (first.PeReader, second.PeReader) |> shouldEqual false
        finally
            if File.Exists tempPath then
                File.Delete tempPath

    /// How a file comes to hold an image that another file may hold too.
    [<RequireQualifiedAccess>]
    type private Placement =
        /// The image's bytes, written out again.
        | Copy
        /// A symbolic link to a file that holds them.
        | FileLink
        /// A name beneath a symbolic link to the directory of a file that holds them.
        | DirectoryLink

    /// A file holding one of `images`, and whether a PDB is beside it.
    type private Placed =
        {
            Image : int
            Placement : Placement
            HasPdb : bool
        }

    type private Image =
        {
            Bytes : byte[]
            /// What a PDB beside it holds.
            Pdb : byte[]
            /// Whether it has its symbols embedded, which are preferred to those in a PDB beside it.
            IsEmbedded : bool
        }

    /// Images that differ in the name of a type, one of them with its symbols embedded.
    let private images : Image[] =
        let source (name : string) : string =
            $"public static class %s{name} {{ public static int Main () {{ return 1; }} }}"

        [|
            for name in [ "First" ; "Second" ] do
                let bytes, pdb = Roslyn.compileWithSidecarSymbols [ source name ]

                yield
                    {
                        Bytes = bytes
                        Pdb = pdb
                        IsEmbedded = false
                    }

            yield
                {
                    Bytes = Roslyn.compileWithSymbols [ source "Third" ]
                    Pdb = "not a PDB"B
                    IsEmbedded = true
                }
        |]

    let private genPlaced : Gen<Placed> =
        gen {
            let! image = Gen.choose (0, images.Length - 1)
            let! placement = Gen.elements [ Placement.Copy ; Placement.FileLink ; Placement.DirectoryLink ]
            let! hasPdb = Gen.elements [ true ; false ]

            return
                {
                    Image = image
                    Placement = placement
                    HasPdb = hasPdb
                }
        }

    /// Puts `placed` somewhere of its own beneath `root`, and returns the path to read it by.
    let private place (root : string) (index : int) (placed : Placed) : string =
        let image = images.[placed.Image]
        let directory = Path.Combine (root, $"%d{index}")
        let target = Path.Combine (root, $"%d{index}-target")

        let write (directory : string) (withImage : bool) : unit =
            Directory.CreateDirectory directory |> ignore<DirectoryInfo>

            if withImage then
                File.WriteAllBytes (Path.Combine (directory, "Image.dll"), image.Bytes)

            if placed.HasPdb then
                File.WriteAllBytes (Path.Combine (directory, "Image.pdb"), image.Pdb)

        let path = Path.Combine (directory, "Image.dll")

        match placed.Placement with
        | Placement.Copy -> write directory true
        | Placement.FileLink ->
            write directory false
            File.WriteAllBytes (target, image.Bytes)
            File.CreateSymbolicLink (path, target) |> ignore<FileSystemInfo>
        | Placement.DirectoryLink ->
            write target true
            Directory.CreateSymbolicLink (directory, target) |> ignore<FileSystemInfo>

        path

    /// A parse is large, and one image is often reached by several paths, so files that hold the same
    /// image share its parse. What is not a function of the image is still each file's own: the path
    /// it was read from, and the symbols beside it.
    [<Test>]
    let ``files that hold one image share its parse, and keep their own paths and symbols`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let property (files : Placed list) : bool =
            let root =
                Path.Combine (Path.GetTempPath (), "PawPrintAssemblyCache", Guid.NewGuid().ToString "N")

            Directory.CreateDirectory root |> ignore<DirectoryInfo>

            try
                let read =
                    files
                    |> List.mapi (fun index placed ->
                        let path = place root index placed
                        placed, path, readAssembly loggerFactory path
                    )

                for placed, path, assembly in read do
                    assembly.OriginalPath |> shouldEqual (Some path)

                    assembly.SequencePoints.IsEmpty
                    |> shouldEqual (not (placed.HasPdb || images.[placed.Image].IsEmbedded))

                    for other, _, otherAssembly in read do
                        Object.ReferenceEquals (assembly.PeReader, otherAssembly.PeReader)
                        |> shouldEqual (placed.Image = other.Image)

                true
            finally
                Directory.Delete (root, true)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 50,
            Prop.forAll (Arb.fromGen (Gen.listOfLength 6 genPlaced)) property
        )

    /// `HostImage` spells the path of the CoreLib the test host has loaded with its links resolved, as
    /// the host reports it, and `FrameworkUnderTest` spells the same file through the devshell's links.
    [<Test>]
    let ``the test host's CoreLib is parsed once, by whichever of its paths it is read`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let loaded = readAssembly loggerFactory HostImage.coreLibPath

        let located =
            FrameworkUnderTest.requireCoreLibPathOf FrameworkUnderTest.defaultRuntime
            |> readAssembly loggerFactory

        Object.ReferenceEquals (loaded.PeReader, located.PeReader) |> shouldEqual true
