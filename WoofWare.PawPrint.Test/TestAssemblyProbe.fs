namespace WoofWare.PawPrint.Test

open System
open System.IO
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestAssemblyProbe =

    /// The image the tests copy about: a small one, because `Assembly.readFile` keeps every parse
    /// it makes, keyed by full path, for the life of the process, and each test here reads a
    /// fresh copy. A copy of the ten-megabyte test assembly per read is more than the test host's
    /// capped heap can keep.
    let private imageSimpleName = "WoofWare.PawPrint.Logging"

    let private imagePath : string =
        typeof<WoofWare.PawPrint.Logging.LoggingConfig>.Assembly.Location

    /// A fresh directory, deleted afterwards, into which the test copies what it needs.
    let private withTempRoot (body : string -> unit) : unit =
        let root =
            Path.Combine (Path.GetTempPath (), "PawPrint-" + Guid.NewGuid().ToString "N")

        Directory.CreateDirectory root |> ignore<DirectoryInfo>

        try
            body root
        finally
            Directory.Delete (root, true)

    let private copyImage (dir : string) (fileName : string) : string =
        Directory.CreateDirectory dir |> ignore<DirectoryInfo>
        let path = Path.Combine (dir, fileName)
        File.Copy (imagePath, path)
        path

    /// The simple name of what the probe reads for `simpleName` from trusted platform assemblies
    /// naming `paths`.
    let private probedName (paths : (string * string) list) (simpleName : string) : string option =
        let _messages, loggerFactory = LoggerFactory.makeTest ()

        AssemblyProbe.tryRead loggerFactory (TpaFixtures.ofMap (Map.ofList paths)) simpleName
        |> Option.map (fun assy -> assy.Name.Name)

    let private recase (upper : bool list) (s : string) : string =
        let upper = List.toArray upper

        s
        |> String.mapi (fun i c ->
            if i < upper.Length && upper.[i] then
                Char.ToUpperInvariant c
            else
                Char.ToLowerInvariant c
        )

    /// CoreCLR's map of the trusted platform assemblies compares names ignoring case.
    [<Test>]
    let ``any casing of the request finds the name in any casing`` () =
        let caseFlags (length : int) : Gen<bool list> =
            Gen.listOfLength length (Gen.elements [ true ; false ])

        let gen =
            gen {
                let! nameCase = caseFlags imageSimpleName.Length
                let! requestCase = caseFlags imageSimpleName.Length
                return nameCase, requestCase
            }

        let property (nameCase : bool list, requestCase : bool list) : unit =
            withTempRoot (fun root ->
                let name = recase nameCase imageSimpleName
                let path = copyImage root (name + ".dll")

                probedName [ name, path ] (recase requestCase imageSimpleName)
                |> shouldEqual (Some imageSimpleName)
            )

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 30, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``a name the trusted platform assemblies do not hold is a miss`` () =
        withTempRoot (fun root ->
            let path = copyImage root (imageSimpleName + ".dll")
            probedName [ imageSimpleName, path ] "WoofWare.PawPrint.Tes" |> shouldEqual None
            probedName [ imageSimpleName, path ] (imageSimpleName + "X") |> shouldEqual None
        )

    /// No directory is listed: a file beside one the trusted platform assemblies name is not
    /// bound unless they name it too.
    [<Test>]
    let ``a file the trusted platform assemblies do not name is a miss, though it sits beside one they do`` () =
        withTempRoot (fun root ->
            let other = copyImage root "Other.dll"
            copyImage root (imageSimpleName + ".dll") |> ignore<string>
            probedName [ "Other", other ] imageSimpleName |> shouldEqual None
        )

    /// CoreCLR then looks along `APP_PATHS`, which is unset, so the bind fails, though another file
    /// of the name exists.
    [<Test>]
    let ``a named file which is missing is a miss, though another file of its name exists`` () =
        withTempRoot (fun root ->
            copyImage (Path.Combine (root, "elsewhere")) (imageSimpleName + ".dll")
            |> ignore<string>

            probedName [ imageSimpleName, Path.Combine (root, imageSimpleName + ".dll") ] imageSimpleName
            |> shouldEqual None

            probedName [ imageSimpleName, Path.Combine (root, "absent", imageSimpleName + ".dll") ] imageSimpleName
            |> shouldEqual None

            // A component which is a file, not a directory.
            File.WriteAllText (Path.Combine (root, "file"), "")

            probedName [ imageSimpleName, Path.Combine (root, "file", imageSimpleName + ".dll") ] imageSimpleName
            |> shouldEqual None
        )

    /// A name the trusted platform assemblies hold that lists but cannot be opened, such as a
    /// dangling symlink, holds nothing either.
    [<Test>]
    let ``a dangling symlink is a miss`` () =
        withTempRoot (fun root ->
            let link = Path.Combine (root, imageSimpleName + ".dll")

            File.CreateSymbolicLink (link, Path.Combine (root, "nowhere.dll"))
            |> ignore<FileSystemInfo>

            copyImage (Path.Combine (root, "elsewhere")) (imageSimpleName + ".dll")
            |> ignore<string>

            probedName [ imageSimpleName, link ] imageSimpleName |> shouldEqual None
        )

    /// A file which exists but cannot be read is not a miss: here it sits beneath a directory
    /// without search permission.
    [<Test>]
    let ``a named file that cannot be reached is an error, not a miss`` () =
        if OperatingSystem.IsWindows () then
            Assert.Ignore "Unix permissions"

        withTempRoot (fun root ->
            let locked = Path.Combine (root, "locked")
            let path = copyImage locked (imageSimpleName + ".dll")

            File.SetUnixFileMode (locked, UnixFileMode.None)

            try
                if File.Exists path then
                    Assert.Ignore "permissions are not enforced for this user"

                Assert.Throws<UnauthorizedAccessException> (fun () ->
                    probedName [ imageSimpleName, path ] imageSimpleName |> ignore<string option>
                )
                |> ignore<UnauthorizedAccessException>
            finally
                File.SetUnixFileMode (
                    locked,
                    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                )
        )

    /// The trusted platform assemblies hold one file per name, so a file that is not an image is
    /// an error rather than a reason to look elsewhere.
    [<Test>]
    let ``a named file that is not an image is an error, not a miss`` () =
        withTempRoot (fun root ->
            let path = Path.Combine (root, imageSimpleName + ".dll")
            File.WriteAllText (path, "not an image")

            Assert.Catch (fun () -> probedName [ imageSimpleName, path ] imageSimpleName |> ignore<string option>)
            |> ignore<exn>
        )
