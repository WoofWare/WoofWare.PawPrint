namespace WoofWare.PawPrint

open System.IO
open Microsoft.Extensions.Logging

/// Finding the file that holds an assembly, given only its simple name.
[<RequireQualifiedAccess>]
module AssemblyProbe =

    /// <summary>
    /// Read the file which <paramref name="dotnetRuntimeDirs"/> names for
    /// <paramref name="simpleName"/>, matching the name ignoring case as CoreCLR's map of the
    /// trusted platform assemblies does. A name outside that map holds nothing, and so does a
    /// file the map names which is not there or cannot be opened, such as a dangling symlink:
    /// CoreCLR then looks only along <c>APP_PATHS</c>, which the host leaves unset, so the bind
    /// fails, whether or not some other file of that name exists. Any other failure to read the
    /// file is an error, and so is an image CoreCLR would not load for execution
    /// (<see cref="ImageAdmission.refusal"/>).
    /// </summary>
    let tryRead
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : TrustedPlatformAssemblies)
        (simpleName : string)
        : DumpedAssembly option
        =
        match TrustedPlatformAssemblies.tryFindIgnoringCase simpleName dotnetRuntimeDirs with
        | None -> None
        | Some (_, path) ->
            let logger = loggerFactory.CreateLogger "AssemblyProbe"
            logger.LogInformation ("Loading assembly from file {AssemblyFileLoadPath}", path)

            let read =
                try
                    Assembly.readFile loggerFactory path |> Some
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> None

            // The map holds one file per simple name, so an image CoreCLR refuses is the answer.
            read |> Option.iter (fun read -> ImageAdmission.require path read)

            read
