namespace WoofWare.PawPrint.Test

open System
open WoofWare.PawPrint

/// This process's settings of the variables by which a host chooses frameworks, for a test that has
/// the App resolve a launch: the launch's environment must have them as this process does.
[<RequireQualifiedAccess>]
module internal InheritedFrameworkChoice =

    /// As `NAME=value` entries.
    let environment : string list =
        HostAssemblies.variablesChoosingFrameworks
        |> List.choose (fun name ->
            Environment.GetEnvironmentVariable name
            |> Option.ofObj
            |> Option.map (fun value -> $"%s{name}=%s{value}")
        )

    /// Those of the variables which are set here and which the framework locator does not follow, so
    /// that the App resolves no launch.
    let unfollowed : string list =
        [ "DOTNET_ROLL_FORWARD_ON_NO_CANDIDATE_FX" ; "DOTNET_DISABLE_RUNTIME_VERSIONS" ]
        |> List.filter (fun name -> not (String.IsNullOrEmpty (Environment.GetEnvironmentVariable name)))
