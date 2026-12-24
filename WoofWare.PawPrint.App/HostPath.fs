namespace WoofWare.PawPrint

open System
open System.IO
open System.Runtime.InteropServices

/// The guest's assembly as the App launches it. Only `HostPath.parse` makes one.
[<NoEquality ; NoComparison>]
type internal GuestLaunch =
    private
        {
            image : string
            assemblyPath : string option
        }

    /// The path the App reads the image, its `runtimeconfig.json` and its framework from.
    member this.Image : string = this.image

    /// `GuestConfig.AssemblyPath`.
    member this.AssemblyPath : string option = this.assemblyPath

/// Naming a file on the host machine the way hostfxr names the app it launches.
module internal HostPath =

    // The BCL's own shim over `realpath(path, NULL)`, which every Unix .NET ships, so that the
    // App needs no libc name that differs between Linux and macOS.
    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_RealPath", SetLastError = true)>]
    extern nativeint private systemNativeRealPath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_Access", SetLastError = true)>]
    extern int private systemNativeAccess([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, int mode)

    /// Whether `path` names something, once its links are followed, as `access(path, F_OK)` says and
    /// so as the host's `file_exists` does. `Path.Exists` says yes to a link that leads nowhere.
    let exists (path : string) : bool = systemNativeAccess (path, 0) = 0

    /// `bytes`, a path the host's kernel returned, as a string the App can open again: `Error`,
    /// naming the bytes, unless they are valid UTF-8. .NET opens a file by the UTF-8 encoding of
    /// its name, so a name that is not UTF-8 has no string that names it, and a lossy decoding
    /// would name a different file.
    let decodePath (bytes : byte[]) : Result<string, string> =
        try
            Ok (Text.UTF8Encoding(false, true).GetString bytes)
        with :? Text.DecoderFallbackException as e ->
            Error $"the path's bytes %s{Convert.ToHexString bytes} are not UTF-8: %s{e.Message}"

    /// The canonical absolute path of the existing file `path` names, with every symbolic link,
    /// `.` and `..` along it resolved, as `realpath(3)` gives it; or `Error`, naming `path`, if
    /// `realpath` fails (for instance, if nothing exists there) or its answer is not UTF-8.
    let realPath (path : string) : Result<string, string> =
        let resolved = systemNativeRealPath path

        if resolved = 0n then
            let errno = Marshal.GetLastPInvokeError ()
            Error $"realpath(%s{path}) failed with errno %d{errno}: %s{Marshal.GetPInvokeErrorMessage errno}"
        else

        try
            let mutable length = 0

            while Marshal.ReadByte (resolved, length) <> 0uy do
                length <- length + 1

            let bytes = Array.zeroCreate<byte> length
            Marshal.Copy (resolved, bytes, 0, length)

            decodePath bytes
            |> Result.mapError (fun reason -> $"realpath(%s{path}) cannot be opened again by name: %s{reason}")
        finally
            // `realpath` allocates its result with `malloc`, and on Unix this is `free`.
            Marshal.FreeHGlobal resolved

    /// How the App launches the assembly the user named as `dllPath`, or `Error`, naming the path,
    /// if a real host might launch it differently.
    ///
    /// On a Unix host, `parse` accepts exactly the `dllPath` which ends in `.dll` and whose
    /// `realPath` succeeds, is a path `AppContextProperties.baseDirectoryOf` accepts (so has no
    /// `:`), and has a last component ending in `.dll` and containing no `\`. The
    /// App then reads the image and its `runtimeconfig.json` from that resolved path, and names
    /// the guest by it, which is what `dotnet <dllPath>` does: hostfxr tests the spelling's
    /// extension, resolves it with `realpath`, and finds the runtimeconfig beside the result.
    /// The spelling's extension is one hostfxr runs. The resolved name's conditions are those
    /// under which .NET's path functions and hostfxr's agree on the runtimeconfig's name, and
    /// the framework locator accepts the path.
    ///
    /// On Windows, the image is read from `dllPath`'s full path, and PawPrint is named no path:
    /// the guest is a Unix process, and a Windows path is not one it could have been launched
    /// from, so it gets no `APP_CONTEXT_BASE_DIRECTORY` and its `GetCommandLineArgs()[0]` is the
    /// image's own name.
    let parse (dllPath : string) : Result<GuestLaunch, string> =
        if not (dllPath.EndsWith (".dll", StringComparison.Ordinal)) then
            Error $"The App launches only a path ending in \".dll\", and %s{dllPath} does not."
        elif OperatingSystem.IsWindows () then
            Ok
                {
                    image = Path.GetFullPath dllPath
                    assemblyPath = None
                }
        else

        match realPath dllPath with
        | Error reason -> Error reason
        | Ok resolved ->
            // `realpath`'s answer is absolute, so it contains a `/`.
            let name = resolved.Substring (resolved.LastIndexOf '/' + 1)

            if not (name.EndsWith (".dll", StringComparison.Ordinal)) then
                Error
                    $"%s{dllPath} resolves to %s{resolved}, whose name does not end in \".dll\", so the App cannot find its runtimeconfig as a real host does."
            elif name.Contains '\\' then
                Error
                    $"%s{dllPath} resolves to %s{resolved}, whose name contains a backslash, which a real host reads as a directory separator when it finds the runtimeconfig."
            else

            // The guest is named by `resolved`, so refuse here what PawPrint would refuse at
            // startup, with the path the user gave.
            match AppContextProperties.baseDirectoryOf resolved with
            | Error reason -> Error $"%s{dllPath} resolves to a path no real host launches an app from: %s{reason}"
            | Ok _ ->
                Ok
                    {
                        image = resolved
                        assemblyPath = Some resolved
                    }
