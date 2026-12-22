namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Text.RegularExpressions
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `OpenFlagsPal` transcribes an upstream enum, the screen the shim applies over
/// it, and each platform's `<fcntl.h>` numbering, so nothing in the type system
/// keeps its numbers right. Its oracles: the PAL values re-read from the pinned
/// `pal_io.h`, and each platform's numbering read from the headers the kernel
/// library's `open-flags.c` probe printed on that platform.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenFlagsPal =

    let private platforms : SimulatedUnixPlatform list =
        [
            SimulatedUnixPlatform.linuxX64
            SimulatedUnixPlatform.linuxArm64
            SimulatedUnixPlatform.macOsArm64
        ]

    // ------------------------------------------------------------ the PAL values

    /// `pal_io.h`'s open flags are one enum with the pipe flags, so a runtime's header defines
    /// the pipe-only values too; `PipeFlagsPal` holds those, and `ConvertOpenFlags` refuses them.
    /// `PAL_O_DIRECTORY` is not here: .NET 11.0.0's shipped shim knows it and the header at its
    /// public tag does not define it, so `OpenDirectoryFlagSeeded.cs` holds it to the shipped shim.
    [<Test>]
    let ``every PAL value is the one the pinned header defines`` () : unit =
        for runtime in EmulatedRuntime.supported do
            let path =
                Path.Combine (
                    FrameworkUnderTest.requireRuntimeSourceOf runtime,
                    "src",
                    "native",
                    "libs",
                    "System.Native",
                    "pal_io.h"
                )

            let pinned =
                Regex.Matches (
                    File.ReadAllText path,
                    @"^\s+PAL_O_(?<name>[A-Z_]+)\s*=\s*0x(?<value>[0-9A-Fa-f]+),",
                    RegexOptions.Multiline
                )
                |> Seq.map (fun m -> m.Groups.["name"].Value, Convert.ToInt32 (m.Groups.["value"].Value, 16))
                |> Map.ofSeq

            let pipeOnly =
                match runtime with
                | EmulatedRuntime.Net10 -> []
                | EmulatedRuntime.Net11 ->
                    [
                        "NONBLOCK_READ", PipeFlagsPal.NonBlockingRead
                        "NONBLOCK_WRITE", PipeFlagsPal.NonBlockingWrite
                    ]

            (runtime, pinned)
            |> shouldEqual (
                runtime,
                Map.ofList (
                    [
                        "RDONLY", OpenFlagsPal.ReadOnly
                        "WRONLY", OpenFlagsPal.WriteOnly
                        "RDWR", OpenFlagsPal.ReadWrite
                        "ACCESS_MODE_MASK", OpenFlagsPal.AccessModeMask
                        "CLOEXEC", OpenFlagsPal.CloseOnExec
                        "CREAT", OpenFlagsPal.Create
                        "EXCL", OpenFlagsPal.Exclusive
                        "TRUNC", OpenFlagsPal.Truncate
                        "SYNC", OpenFlagsPal.Synchronous
                        "NOFOLLOW", OpenFlagsPal.NoFollow
                    ]
                    @ pipeOnly
                )
            )

    // -------------------------------------------------------- the platform numbers

    /// The `HEADER` lines of the probe's output on `platform`'s kernel.
    let private headers (platform : SimulatedUnixPlatform) : Map<string, int> =
        let leaf =
            match SimulatedUnixPlatform.flavour platform, SimulatedUnixPlatform.architecture platform with
            | SimulatedUnixFlavour.Linux, SimulatedUnixArchitecture.X64 -> "linuxX64"
            | SimulatedUnixFlavour.Linux, SimulatedUnixArchitecture.Arm64 -> "linuxArm64"
            | SimulatedUnixFlavour.Darwin, SimulatedUnixArchitecture.Arm64 -> "darwin"
            | flavour, architecture -> failwith $"no probe output for %O{flavour} on %O{architecture}"

        let resource = $"WoofWare.PawPrint.Test.openFlags.%s{leaf}.txt"

        use stream =
            match Assembly.GetExecutingAssembly().GetManifestResourceStream resource with
            | null -> failwith $"embedded resource %s{resource} not found"
            | stream -> stream

        use reader = new StreamReader (stream)

        reader.ReadToEnd().Split ('\n', StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun line ->
            match line.Split '\t' with
            | [| "HEADER" ; name ; value |] -> Some (name, Convert.ToUInt32 (value, 16) |> int)
            | _ -> None
        )
        |> Map.ofArray

    /// What `ConvertOpenFlags` hands `open(2)` on the platform whose probe
    /// printed `header`, transcribed from the C: the access mode under its
    /// four-bit mask first, then any bit it does not know, each -1; otherwise
    /// each PAL bit's `<fcntl.h>` bit. .NET 11's knows 0x1000 as well.
    let private convertOpenFlags (runtime : EmulatedRuntime) (header : Map<string, int>) (flags : int) : int option =
        let directory =
            match runtime with
            | EmulatedRuntime.Net10 -> []
            | EmulatedRuntime.Net11 -> [ 0x1000, "O_DIRECTORY" ]

        let known = (0x3FF, directory) ||> List.fold (fun known (pal, _) -> known ||| pal)

        let access =
            match flags &&& 0xF with
            | 0 -> Some header.["O_RDONLY"]
            | 1 -> Some header.["O_WRONLY"]
            | 2 -> Some header.["O_RDWR"]
            | _ -> None

        match access with
        | None -> None
        | Some _ when flags &&& ~~~known <> 0 -> None
        | Some access ->
            [
                0x10, "O_CLOEXEC"
                0x20, "O_CREAT"
                0x40, "O_EXCL"
                0x80, "O_TRUNC"
                0x100, "O_SYNC"
                0x200, "O_NOFOLLOW"
            ]
            |> List.append directory
            |> List.fold (fun word (pal, name) -> if flags &&& pal <> 0 then word ||| header.[name] else word) access
            |> Some

    [<Test>]
    let ``every PAL word up to 0x10000 converts as the shim converts it`` () : unit =
        for runtime in EmulatedRuntime.supported do
            for platform in platforms do
                let header = headers platform

                for flags in 0..0xFFFF do
                    (runtime, flags, OpenFlagsPal.decode runtime platform flags)
                    |> shouldEqual (runtime, flags, convertOpenFlags runtime header flags)

    [<Test>]
    let ``every PAL word converts as the shim converts it`` () : unit =
        for runtime in EmulatedRuntime.supported do
            for platform in platforms do
                let header = headers platform

                let property =
                    Prop.forAll
                        (Arb.fromGen (Gen.choose (Int32.MinValue, Int32.MaxValue)))
                        (fun flags ->
                            OpenFlagsPal.decode runtime platform flags = convertOpenFlags runtime header flags
                            |> Prop.label $"%O{runtime} %O{platform} 0x%x{flags}"
                        )

                Check.One (Config.QuickThrowOnFailure.WithMaxTest 10000, property)

    [<Test>]
    let ``an open adds O_NOCTTY on Net11 alone, to every word the shim admits`` () : unit =
        for platform in platforms do
            let noControllingTerminal = (headers platform).["O_NOCTTY"]

            for flags in 0..0xFFFF do
                OpenFlagsPal.openWord EmulatedRuntime.Net10 platform flags
                |> shouldEqual (OpenFlagsPal.decode EmulatedRuntime.Net10 platform flags)

                OpenFlagsPal.openWord EmulatedRuntime.Net11 platform flags
                |> shouldEqual (
                    OpenFlagsPal.decode EmulatedRuntime.Net11 platform flags
                    |> Option.map (fun word -> word ||| noControllingTerminal)
                )

    [<Test>]
    let ``opendir's word is O_RDONLY|O_NONBLOCK|O_DIRECTORY|O_CLOEXEC`` () : unit =
        for platform in platforms do
            let header = headers platform

            OpenFlagsPal.directoryStream platform
            |> shouldEqual (
                header.["O_RDONLY"]
                ||| header.["O_NONBLOCK"]
                ||| header.["O_DIRECTORY"]
                ||| header.["O_CLOEXEC"]
            )

    // ------------------------------------------------- what the kernel makes of it

    let private bootedOn (platform : SimulatedUnixPlatform) : UnixSystem<int, string, KernelAddress> =
        UnixSystem.initial platform
        |> (Launched.bootWith
                (Launched.credentials (
                    Credentials.ofIds
                        (UserId.parseOrFail "TestOpenFlagsPal" 1000u)
                        (GroupId.parseOrFail "TestOpenFlagsPal" 1000u)
                        []
                ))
                UnixSystem.pipedStandardStreams
                0
                (CpuId 0))

    /// A guest on .NET 11 can ask for `O_CREAT|O_DIRECTORY`, which the emulated
    /// kernel refuses before it reads the path: EINVAL, where an unreadable path
    /// is otherwise EFAULT. Real Linux answers so only from 6.4, so no guest
    /// compares this with the host.
    [<Test>]
    let ``O_CREAT with O_DIRECTORY is refused ahead of an unreadable path`` () : unit =
        for platform in platforms do
            let system = bootedOn platform

            let openUnreadable (flags : int) : OpenOutcome =
                let word =
                    OpenFlagsPal.openWord EmulatedRuntime.Net11 platform flags
                    |> Option.defaultWith (fun () -> failwith $"the shim refuses 0x%x{flags}")

                UnixNamespace.openPath (LoneProcess.leader system) PathArgumentBytes.Unreadable word 0o644 system
                |> fst

            openUnreadable OpenFlagsPal.Create
            |> shouldEqual (OpenOutcome.Answered (DescriptorAnswer.Failed UnixError.EFAULT))

            openUnreadable (OpenFlagsPal.Create ||| OpenFlagsPal.Directory)
            |> shouldEqual (OpenOutcome.Answered (DescriptorAnswer.Failed UnixError.EINVAL))

    /// Every word .NET 10's shim can hand the kernel is one the kernel library
    /// answers, and so is every word .NET 11's can but those that ask for
    /// `O_DIRECTORY` with a write access mode, `O_TRUNC` or `O_NOFOLLOW`, which
    /// the kernel library refuses. (With `O_CREAT` as well it answers EINVAL.)
    [<Test>]
    let ``the kernel refuses no word the shim can pass but some with O_DIRECTORY`` () : unit =
        for platform in platforms do
            let system = bootedOn platform

            let refused (flags : int) : bool =
                let has (bit : int) : bool = flags &&& bit <> 0

                has OpenFlagsPal.Directory
                && not (has OpenFlagsPal.Create)
                && (flags &&& OpenFlagsPal.AccessModeMask <> OpenFlagsPal.ReadOnly
                    || has OpenFlagsPal.Truncate
                    || has OpenFlagsPal.NoFollow)

            let words =
                [
                    yield OpenFlagsPal.directoryStream platform, false
                    for runtime in EmulatedRuntime.supported do
                        for flags in 0..0x1FFF do
                            match OpenFlagsPal.openWord runtime platform flags with
                            | Some word -> yield word, refused flags
                            | None -> ()
                ]

            // Three access modes and the six bits, or .NET 11's seven.
            words.Length |> shouldEqual (1 + 3 * 64 + 3 * 128)

            for word, refused in words do
                let opened =
                    try
                        UnixNamespace.openPath
                            (LoneProcess.leader system)
                            (PathArgumentBytes.Bytes (UnixPath.toByteString (UnixPath.parseOrFail "test" "/")))
                            word
                            0o644
                            system
                        |> fst
                        |> Some
                    with :? UnmodelledException ->
                        None

                match opened, refused with
                | Some (OpenOutcome.Answered _), false
                | None, true -> ()
                | outcome, _ -> failwith $"%O{platform} 0x%x{word}: expected refused = %b{refused}, got %A{outcome}"
