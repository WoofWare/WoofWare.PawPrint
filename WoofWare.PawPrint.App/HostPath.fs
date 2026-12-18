namespace WoofWare.PawPrint

open System
open System.IO
open System.Runtime.InteropServices

/// Where the App finds the guest's assembly on the host, and how it names it to PawPrint.
type internal GuestLaunchPath =
    {
        /// The path the App reads the image, its `runtimeconfig.json` and its framework from.
        HostPath : string
        /// `GuestConfig.AssemblyPath`.
        AssemblyPath : string option
    }

/// Naming a file on the host machine the way hostfxr names the app it launches.
module internal HostPath =

    // The BCL's own shim over `realpath(path, NULL)`, which every Unix .NET ships, so that the
    // App needs no libc name that differs between Linux and macOS.
    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_RealPath", SetLastError = true)>]
    extern nativeint private systemNativeRealPath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path)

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
    /// `.` and `..` along it resolved, as `realpath(3)` gives it. hostfxr names an app by this
    /// before hostpolicy runs it, so it is what a real launch reports as the app's path.
    ///
    /// Throws, naming `path` and the error, if `realpath` fails: for instance, if nothing exists
    /// there.
    let realPath (path : string) : string =
        let resolved = systemNativeRealPath path

        if resolved = 0n then
            let errno = Marshal.GetLastPInvokeError ()
            failwith $"realpath(%s{path}) failed with errno %d{errno}: %s{Marshal.GetPInvokeErrorMessage errno}"

        try
            let mutable length = 0

            while Marshal.ReadByte (resolved, length) <> 0uy do
                length <- length + 1

            let bytes = Array.zeroCreate<byte> length
            Marshal.Copy (resolved, bytes, 0, length)

            match decodePath bytes with
            | Ok s -> s
            | Error reason -> failwith $"realpath(%s{path}) cannot be opened again by name: %s{reason}"
        finally
            // `realpath` allocates its result with `malloc`, and on Unix this is `free`.
            Marshal.FreeHGlobal resolved

    /// How the App launches the assembly at `dllPath`, which must exist.
    ///
    /// On a Unix host, by `realPath`, for reading and naming alike, as hostfxr resolves an app's
    /// path once and then reads its runtimeconfig beside the resolved path. On Windows, the
    /// image is read from its full path, and PawPrint is named no path: the guest is a Unix
    /// process, and a Windows path is not one it could have been launched from, so it gets no
    /// `APP_CONTEXT_BASE_DIRECTORY` and its `GetCommandLineArgs()[0]` is the image's own name.
    let resolveGuest (dllPath : string) : GuestLaunchPath =
        if OperatingSystem.IsWindows () then
            {
                HostPath = Path.GetFullPath dllPath
                AssemblyPath = None
            }
        else
            let resolved = realPath dllPath

            {
                HostPath = resolved
                AssemblyPath = Some resolved
            }
