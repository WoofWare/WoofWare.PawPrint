namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
open WoofWare.PosixKernel

/// Guests for the F# which `docs/user` shows, which takes the path of a DLL and the directories to
/// load its assemblies from.
[<RequireQualifiedAccess>]
module UserGuideGuest =

    /// Compiles the console program `source`, and runs `body` on the path of its DLL.
    let withDll (source : string) (body : string -> 'a) : 'a =
        let directory = (Directory.CreateTempSubdirectory "pawprint-user-guide-").FullName

        try
            let dll = Path.Combine (directory, "Guest.dll")
            File.WriteAllBytes (dll, Roslyn.compile [ source ])
            body dll
        finally
            Directory.Delete (directory, true)

    /// Where a guest on a machine of `platform` loads its assemblies from. Outside the Nix devshell,
    /// which alone names a pack of each platform's CoreLib, the calling test is ignored.
    let runtimeDirs (platform : SimulatedUnixPlatform) : ImmutableArray<string> =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore<string>

        FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory
