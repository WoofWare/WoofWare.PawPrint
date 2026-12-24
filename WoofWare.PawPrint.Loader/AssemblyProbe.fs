namespace WoofWare.PawPrint

open System.IO
open Microsoft.Extensions.Logging

/// Finding the file that holds an assembly, given only its simple name.
[<RequireQualifiedAccess>]
module AssemblyProbe =

    /// The path and image of the file that `trusted` names for `simpleName`, or `None` if it names
    /// none, or one that is not there.
    let private tryFind
        (loggerFactory : ILoggerFactory)
        (trusted : TrustedPlatformAssemblies)
        (simpleName : string)
        : (string * DumpedAssembly) option
        =
        match TrustedPlatformAssemblies.tryFindIgnoringCase simpleName trusted with
        | None -> None
        | Some (_, path) ->
            loggerFactory
                .CreateLogger("AssemblyProbe")
                .LogInformation ("Loading assembly from file {AssemblyFileLoadPath}", path)

            // The host does not check that the files it lists exist, so CoreCLR finds a missing one
            // only here. It then looks along `APP_PATHS`, which the host leaves unset, and nowhere
            // else: another file of the same name is not a substitute.
            try
                Some (path, Assembly.readFile loggerFactory path)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> None

    /// <summary>
    /// Read the file that <paramref name="trusted"/> names for <paramref name="simpleName"/>, ignoring
    /// the name's case as CoreCLR's map of the trusted platform assemblies does. <c>None</c> if it
    /// names none, or if the file is missing, as at the end of a dangling symlink. Any other failure
    /// to read the file is an error, and so is an image CoreCLR would not load for execution in a
    /// process whose native runtime is <paramref name="native"/>
    /// (<see cref="ImageAdmission.refusal"/>).
    /// </summary>
    let tryRead
        (loggerFactory : ILoggerFactory)
        (native : NativeRuntimeMachine)
        (trusted : TrustedPlatformAssemblies)
        (simpleName : string)
        : DumpedAssembly option
        =
        tryFind loggerFactory trusted simpleName
        |> Option.map (fun (path, read) ->
            ImageAdmission.require native path read
            read
        )

    /// <summary>
    /// The CoreLib a run binding from <paramref name="trusted"/> binds, found as
    /// <see cref="tryRead"/> finds any assembly, but not admitted: a reference that binds it admits
    /// it. <c>None</c> if there is none.
    /// </summary>
    /// <remarks>
    /// CoreCLR binds CoreLib before any other image, so facts of its runtime, such as which native
    /// runtime executes the process (<see cref="NativeRuntimeMachine.ofCoreLib"/>), are known before
    /// any image is admitted. PawPrint finds a run's CoreLib by following the entry image's base
    /// types, reading other images on the way; this reads it ahead of that.
    /// </remarks>
    let tryReadCoreLib (loggerFactory : ILoggerFactory) (trusted : TrustedPlatformAssemblies) : DumpedAssembly option =
        tryFind loggerFactory trusted "System.Private.CoreLib" |> Option.map snd
