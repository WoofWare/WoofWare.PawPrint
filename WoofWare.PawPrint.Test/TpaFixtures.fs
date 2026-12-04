namespace WoofWare.PawPrint.Test

open WoofWare.PawPrint

/// Trusted platform assemblies built by hand, for tests whose binding is not what a host computes:
/// a state that binds nothing, or a map naming chosen files.
[<RequireQualifiedAccess>]
module TpaFixtures =

    /// `paths` (simple name to absolute `.dll` path) as trusted platform assemblies; fails if
    /// `TrustedPlatformAssemblies.tryCreate` refuses them.
    let ofMap (paths : Map<string, string>) : TrustedPlatformAssemblies =
        match TrustedPlatformAssemblies.tryCreate paths with
        | Ok tpa -> tpa
        | Error refusal -> failwith $"The test's trusted platform assemblies are refused: %A{refusal}"

    /// Trusted platform assemblies naming nothing, for a state that binds no assembly it has not
    /// been given.
    let empty : TrustedPlatformAssemblies = ofMap Map.empty

    /// `tpa` with `name` naming `path`, in place of whatever file it named.
    let withEntry (name : string) (path : string) (tpa : TrustedPlatformAssemblies) : TrustedPlatformAssemblies =
        TrustedPlatformAssemblies.toMap tpa |> Map.add name path |> ofMap

    /// `tpa` with every `.dll` file directly in `directory` named by its file name without `.dll`,
    /// in place of whatever file `tpa` named for that name: the directory's assemblies bind ahead
    /// of `tpa`'s.
    let withDirectory (directory : string) (tpa : TrustedPlatformAssemblies) : TrustedPlatformAssemblies =
        System.IO.Directory.EnumerateFiles directory
        |> Seq.filter (fun path -> path.EndsWith (".dll", System.StringComparison.Ordinal))
        |> Seq.fold
            (fun (paths : Map<string, string>) path ->
                Map.add (System.IO.Path.GetFileNameWithoutExtension path) path paths
            )
            (TrustedPlatformAssemblies.toMap tpa)
        |> ofMap

    /// Trusted platform assemblies naming every `.dll` file directly in each of `directories`, by
    /// its file name without `.dll`; of two files of one name, the earlier directory's.
    let ofDirectories (directories : string list) : TrustedPlatformAssemblies =
        List.foldBack withDirectory directories empty
