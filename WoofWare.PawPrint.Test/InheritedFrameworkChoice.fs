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

    /// Those of the variables which are set here. With any of them, the App may resolve other frameworks
    /// than a launch's runtimeconfig names, or refuse every launch.
    let set : string list =
        HostAssemblies.variablesChoosingFrameworks
        |> List.filter (fun name -> not (String.IsNullOrEmpty (Environment.GetEnvironmentVariable name)))
