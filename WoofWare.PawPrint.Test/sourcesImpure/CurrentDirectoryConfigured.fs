namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `CurrentDirectoryConfigured.cs`.
[<ImpureGuests>]
module CurrentDirectoryConfigured =

    /// A seed holding exactly the chain of directories `path` names, so that a
    /// process really can be started there. The kernel resolves its current
    /// directory when it is built, so a case configuring one must seed it —
    /// no process is ever started in a directory that does not exist.
    let private directoryChain (path : string) : Map<DirectoryEntryName, SeedEntry> =
        path.Split '/'
        |> Array.filter (fun segment -> segment <> "")
        |> Array.rev
        |> Array.fold
            (fun contents segment ->
                Map.ofList
                    [
                        DirectoryEntryName.parseOrFail "test current directory" segment, SeedEntry.directory contents
                    ]
            )
            FileSystemSeed.empty

    /// Build one registration of `CurrentDirectoryConfigured.cs`. The guest
    /// echoes the directory it observed to stdout, so the assertion is
    /// that the bytes it printed are the UTF-8 of the path we configured —
    /// which pins the whole chain (`KernelConfig.CurrentDirectory` ->
    /// `EmulatedKernel.withFileSystemAndCurrentDirectory` -> `SystemNative_GetCwd` -> CoreLib's
    /// buffer dance -> `Marshal.PtrToStringUTF8`) to an exact value, not a shape.
    let private currentDirectoryCase (dir : string) : EndToEndTestCase =
        {
            FileName = "CurrentDirectoryConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    CurrentDirectory = AbsoluteUnixPath.parseOrFail "test current directory" dir
                    FileSystem = directoryChain dir
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes dir)
                )
        }

    /// A directory whose UTF-8 encoding exceeds the 256 bytes CoreLib's
    /// `Interop.Sys.GetCwd()` stackallocs, so that the first `SystemNative_GetCwd`
    /// must fail with ERANGE and the guest must take its ArrayPool
    /// grow-and-retry branch. Several segments rather than one long name, so
    /// that the separators have to survive the retry too.
    let longCurrentDirectory : string =
        List.replicate 20 "0123456789abcdef"
        |> List.fold (fun acc seg -> acc + "/" + seg) ""

    /// A directory of only 121 UTF-16 characters but 264 UTF-8 bytes: under the
    /// 256-byte stackalloc if you measure it in `string` length, over it if you
    /// measure the bytes the kernel actually writes. ERANGE is a *byte* rule,
    /// so this must still take the grow-and-retry branch; an implementation
    /// that compared `bufferSize` against the character count would silently
    /// overrun here rather than retry. ``The long current-directory cases
    /// really do overflow CoreLib's stackalloc``, in `TestImpureCases`, asserts
    /// those two counts.
    let multiByteCurrentDirectory : string =
        // Per segment (including its leading separator): é×5 at 2 UTF-8 bytes,
        // 中×3 at 3, 🐶×1 at 4 (and a surrogate pair, so 2 UTF-16 chars) = 24
        // bytes and 11 chars. A mix, so the test cannot accidentally pass under
        // a wrong-but-constant bytes-per-character assumption.
        List.replicate 11 "é中éé中🐶ééé中" |> List.fold (fun acc seg -> acc + "/" + seg) ""

    let registrations () : ImpureRegistration list =
        [
            // Both of these have a current directory whose UTF-8 encoding
            // overflows the 256 bytes `Interop.Sys.GetCwd()` stackallocs, so
            // `SystemNative_GetCwd` returns NULL with errno=ERANGE and the
            // guest takes its ArrayPool grow-and-retry branch. That branch runs
            // through `Interop.Sys.GetLastErrorInfo()`, which converts the raw
            // errno with `SystemNative_ConvertErrorPlatformToPal` and compares
            // the result against `Interop.Error.ERANGE` to decide whether to
            // retry or throw — so these are the cases that exercise that
            // handler against *real* CoreLib, including its `Interop.Error`
            // enum return type, rather than a hand-rolled P/Invoke declaration.
            ImpureRegistration.runs (currentDirectoryCase longCurrentDirectory)
            ImpureRegistration.runs (currentDirectoryCase multiByteCurrentDirectory)
            // The default current directory is part of PawPrint's replay
            // contract: a guest that resolves a relative path must get the same
            // answer on every machine, so the default has to be a fixed value
            // rather than the host's. Registered explicitly (rather than relying
            // on the other cases) so that a change to `defaultCurrentDirectory`
            // fails a test that says so.
            ImpureRegistration.runs (currentDirectoryCase "/")
            ImpureRegistration.runs (currentDirectoryCase "/home/pawprint/work")
            // Non-ASCII, but short enough for the 256-byte stackalloc, so CoreLib decodes the UTF-8
            // straight out of that buffer rather than out of a rented array.
            ImpureRegistration.runs (currentDirectoryCase "/héllo/中文/🐶")
        ]
