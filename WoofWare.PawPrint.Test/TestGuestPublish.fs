namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework

/// Test hosts running from one checkout must be able to publish one guest project at the same
/// time, so what one host's publish builds and writes must be out of reach of every other's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs `dotnet publish` on a project CI restores for the `Guest` runners alone; `Explicit` keeps it
// out of a bare `dotnet test`, and CI selects it by category. See AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestGuestPublish =

    let private projectName = "WoofWare.PawPrint.Test.ConsumerCases"

    let private publish (host : Guid) : PublishedGuest =
        GuestPublish.publish
            host
            projectName
            $"%s{projectName}.csproj"
            projectName
            [ FrameworkUnderTest.sharedFrameworkDirectory () ]

    /// Every file below `directory`, by its path relative to `directory`, with its last write time
    /// and a hash of its contents.
    let private snapshot (directory : string) : Map<string, DateTime * string> =
        Directory.EnumerateFiles (directory, "*", SearchOption.AllDirectories)
        |> Seq.map (fun file ->
            Path.GetRelativePath (directory, file),
            (File.GetLastWriteTimeUtc file, Convert.ToHexString (SHA256.HashData (File.ReadAllBytes file)))
        )
        |> Map.ofSeq

    [<Test>]
    let ``one host's publish and removal leave another host's files alone`` () : unit =
        let first = Guid.NewGuid ()
        let second = Guid.NewGuid ()
        let firstDirectory = GuestPublish.hostDirectory first projectName
        let secondDirectory = GuestPublish.hostDirectory second projectName

        try
            let firstGuest = publish first
            let before = snapshot firstDirectory

            // The publish itself, and what the build that made it wrote on the way: the restore's
            // output and the compiler's.
            let expected =
                [
                    Path.GetRelativePath (firstDirectory, firstGuest.Dll)
                    Path.Combine ("obj", projectName, "project.assets.json")
                    Path.Combine ("obj", projectName, "release", $"%s{projectName}.dll")
                    Path.Combine ("bin", projectName, "release", $"%s{projectName}.dll")
                ]

            expected
            |> List.filter (fun file -> not (before.ContainsKey file))
            |> shouldBeEmpty

            let secondGuest = publish second
            secondGuest.Dll |> shouldNotEqual firstGuest.Dll
            snapshot firstDirectory |> shouldEqual before

            // Each is a whole publish: the same files, whichever host made it.
            let names (guest : PublishedGuest) : Set<string> =
                snapshot guest.Directory |> Map.keys |> Set.ofSeq

            names secondGuest |> shouldEqual (names firstGuest)

            GuestPublish.remove second projectName
            Directory.Exists secondDirectory |> shouldEqual false
            snapshot firstDirectory |> shouldEqual before

            // A second publish into a directory a fixture may already be reading is refused.
            let refusal = Assert.Throws<exn> (fun () -> publish first |> ignore)
            refusal.Message.Contains "already published" |> shouldEqual true
            snapshot firstDirectory |> shouldEqual before

            GuestPublish.remove first projectName
            Directory.Exists firstDirectory |> shouldEqual false
        finally
            GuestPublish.remove first projectName
            GuestPublish.remove second projectName
