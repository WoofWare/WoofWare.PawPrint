namespace WoofWare.PawPrint.Test

open System.IO
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Guests for the F# which `docs/user` shows, which takes the path of a DLL and the assemblies it
/// can load.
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

    /// The assemblies a guest on a machine of `platform` can load. Outside the Nix devshell,
    /// which alone names a pack of each platform's CoreLib, the calling test is ignored.
    let assemblies (platform : SimulatedUnixPlatform) : TrustedPlatformAssemblies =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore<string>

        FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory
