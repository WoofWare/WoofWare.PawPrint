namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `HostPath.realPath`, which the App names a guest's assembly by, as hostfxr names an app by
/// the `realpath(3)` of the path it was given. Checked against `FrameworkUnderTest.resolveLinks`,
/// which resolves links by a separate walk.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostPath =

    /// A scratch tree holding `releases/v1/Guest.dll`, with `current` a relative link to
    /// `releases/v1` and `Linked.dll` an absolute link to the assembly.
    let private withTree (body : string -> unit) : unit =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "realpath(3) and this tree's symbolic links are a Unix host's."

        let root = Directory.CreateTempSubdirectory "pawprint-host-path-"

        try
            let release =
                Directory.CreateDirectory (Path.Combine (root.FullName, "releases", "v1"))

            File.WriteAllBytes (Path.Combine (release.FullName, "Guest.dll"), [||])

            Directory.CreateSymbolicLink (Path.Combine (root.FullName, "current"), Path.Combine ("releases", "v1"))
            |> ignore<FileSystemInfo>

            File.CreateSymbolicLink (
                Path.Combine (root.FullName, "Linked.dll"),
                Path.Combine (release.FullName, "Guest.dll")
            )
            |> ignore<FileSystemInfo>

            body root.FullName
        finally
            root.Delete true

    [<Test>]
    let ``Every link along the path is resolved, as realpath does`` () : unit =
        withTree (fun root ->
            let expected =
                FrameworkUnderTest.resolveLinks (Path.Combine (root, "releases", "v1", "Guest.dll"))

            for spelling in
                [
                    Path.Combine (root, "releases", "v1", "Guest.dll")
                    Path.Combine (root, "current", "Guest.dll")
                    Path.Combine (root, "Linked.dll")
                    Path.Combine (root, "current", "..", "v1", "Guest.dll")
                ] do
                HostPath.realPath spelling |> shouldEqual expected

            expected |> shouldContainText (Path.Combine ("releases", "v1", "Guest.dll"))
        )

    [<Test>]
    let ``A path's bytes decode exactly when they are UTF-8`` () : unit =
        let utf8 = Text.UTF8Encoding (false, true)

        let property (bytes : byte[]) : bool =
            let strict =
                try
                    Some (utf8.GetString bytes)
                with :? Text.DecoderFallbackException ->
                    None

            match HostPath.decodePath bytes, strict with
            | Ok decoded, Some expected -> decoded = expected
            | Error _, None -> true
            | _ -> false

        FsCheck.Check.One (
            FsCheck.Config.QuickThrowOnFailure.WithMaxTest 2000,
            FsCheck.FSharp.Prop.forAll
                (FsCheck.FSharp.ArbMap.defaults |> FsCheck.FSharp.ArbMap.arbitrary<byte[]>)
                property
        )

        let accented = "/opt/caf\u00e9/Guest.dll"

        HostPath.decodePath (Text.Encoding.UTF8.GetBytes accented)
        |> shouldEqual (Ok accented)

        match HostPath.decodePath [| 0x2Fuy ; 0xFFuy |] with
        | Ok s -> failwith $"decoded invalid UTF-8 as %A{s}"
        | Error message -> message |> shouldContainText "FF"

    [<Test>]
    let ``A path that does not exist is refused, naming it`` () : unit =
        withTree (fun root ->
            let missing = Path.Combine (root, "absent", "Guest.dll")

            let exn = Assert.Throws (fun () -> HostPath.realPath missing |> ignore<string>)

            exn.Message |> shouldContainText missing
        )

    [<Test>]
    let ``On a Unix host, the App reads the assembly from the path it names it by`` () : unit =
        withTree (fun root ->
            let launch = HostPath.resolveGuest (Path.Combine (root, "current", "Guest.dll"))

            let expected =
                FrameworkUnderTest.resolveLinks (Path.Combine (root, "releases", "v1", "Guest.dll"))

            launch.HostPath |> shouldEqual expected
            launch.AssemblyPath |> shouldEqual (Some expected)
        )
