namespace WoofWare.PawPrint

open System.Reflection.PortableExecutable

/// <summary>
/// The architecture a native CoreCLR is compiled for, <c>IMAGE_FILE_MACHINE_NATIVE</c>
/// (<c>pedecoder.h</c>), among those whose runtime packs PawPrint interprets.
/// </summary>
[<RequireQualifiedAccess>]
type NativeArchitecture =
    | X64
    | Arm64

/// <summary>
/// The OS a native CoreCLR is compiled for, as the <c>IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE</c>
/// (<c>pedecoder.h</c>) it XORs into the machine of a ReadyToRun image compiled for it.
/// </summary>
[<RequireQualifiedAccess>]
type NativeOperatingSystem =
    | Apple
    | FreeBSD
    | OpenBSD
    | Linux
    | NetBSD
    | SunOS
    /// Any OS <c>pedecoder.h</c> gives no override, such as Windows: a ReadyToRun image compiled
    /// for it carries its architecture's own machine.
    | WithoutOverride

/// <summary>
/// Which native CoreCLR build executes a run, as the two machine values it is compiled with:
/// <c>IMAGE_FILE_MACHINE_NATIVE</c>, its architecture's machine, and
/// <c>IMAGE_FILE_MACHINE_NATIVE_NI</c>, the machine of a ReadyToRun image compiled for it (the
/// architecture's machine XORed with its OS's <c>IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE</c>, which is
/// <c>0</c> on an OS that has none).
/// </summary>
/// <remarks>
/// This is a fact of the runtime, not of the emulated kernel: the kernel says what the guest could
/// learn by asking the OS, and the CoreLib flavour comes from the runtime-dir list.
/// <see cref="NativeRuntimeMachine.ofCoreLib"/> reads it from the CoreLib a run loads, which is
/// compiled with that native runtime and carries its <c>IMAGE_FILE_MACHINE_NATIVE_NI</c>.
/// </remarks>
type NativeRuntimeMachine =
    private
        {
            _Architecture : NativeArchitecture
            _OperatingSystem : NativeOperatingSystem
            _NativeImage : Machine
        }

    /// The architecture the native runtime is compiled for.
    member this.Architecture : NativeArchitecture = this._Architecture

    /// The OS the native runtime is compiled for.
    member this.OperatingSystem : NativeOperatingSystem = this._OperatingSystem

    /// <summary><c>IMAGE_FILE_MACHINE_NATIVE</c>: the architecture's own machine.</summary>
    member this.Native : Machine =
        match this._Architecture with
        | NativeArchitecture.X64 -> Machine.Amd64
        | NativeArchitecture.Arm64 -> Machine.Arm64

    /// <summary>
    /// <c>IMAGE_FILE_MACHINE_NATIVE_NI</c>: the machine a ReadyToRun image compiled for this runtime
    /// carries.
    /// </summary>
    member this.NativeImage : Machine = this._NativeImage

    override this.ToString () : string =
        $"%A{this._Architecture} %A{this._OperatingSystem} (native-image machine 0x%04X{uint16 this._NativeImage})"

[<RequireQualifiedAccess>]
module NativeRuntimeMachine =
    /// <summary>
    /// Every <c>IMAGE_FILE_MACHINE_NATIVE_OS_OVERRIDE</c> a supported runtime's <c>pedecoder.h</c>
    /// defines, with the OS it is defined for: Apple, FreeBSD, OpenBSD, Linux, NetBSD, SunOS, and
    /// the <c>0</c> of every other OS.
    /// </summary>
    let private osOverrides : (uint16 * NativeOperatingSystem) list =
        [
            0x4644us, NativeOperatingSystem.Apple
            0xADC4us, NativeOperatingSystem.FreeBSD
            0xADC5us, NativeOperatingSystem.OpenBSD
            0x7B79us, NativeOperatingSystem.Linux
            0x1993us, NativeOperatingSystem.NetBSD
            0x1992us, NativeOperatingSystem.SunOS
            0us, NativeOperatingSystem.WithoutOverride
        ]

    /// <summary>
    /// The native runtime whose CoreLib carries <paramref name="machine"/> in its COFF header, or
    /// <c>None</c> if no supported architecture's does under any OS override.
    /// </summary>
    /// <remarks>
    /// An IL-only CoreLib names no native runtime: its project builds it <c>AnyCPU</c>, so it
    /// carries <c>I386</c> whatever it was compiled for.
    /// </remarks>
    let ofCoreLibMachine (machine : Machine) : NativeRuntimeMachine option =
        let names (architecture : NativeArchitecture) (archMachine : Machine) : NativeRuntimeMachine option =
            osOverrides
            |> List.tryPick (fun (o, os) ->
                if uint16 archMachine ^^^ o = uint16 machine then
                    Some
                        {
                            _Architecture = architecture
                            _OperatingSystem = os
                            _NativeImage = machine
                        }
                else
                    None
            )

        // No machine is named by both: `TestNativeRuntimeMachine` checks every 16-bit value.
        names NativeArchitecture.X64 Machine.Amd64
        |> Option.orElse (names NativeArchitecture.Arm64 Machine.Arm64)

    /// <summary>
    /// The native runtime that executes a run whose CoreLib is <paramref name="corelib"/>. Fails
    /// unless the CoreLib is ReadyToRun-compiled and its COFF machine names a native runtime
    /// (<see cref="ofCoreLibMachine"/>).
    /// </summary>
    let ofCoreLib (corelib : DumpedAssembly) : NativeRuntimeMachine =
        let headers = corelib.PEImageHeaders
        let machine = headers.Machine
        let path = corelib.OriginalPath |> Option.defaultValue "read from no file"

        // Only a ReadyToRun image's machine is IMAGE_FILE_MACHINE_NATIVE_NI. An IL-only image built
        // for one architecture carries that architecture's machine with no OS in it, which
        // `ofCoreLibMachine` would read as the no-override OS's.
        match headers.ReadyToRunHeader with
        | None ->
            failwith
                $"CoreLib %s{corelib.DefinitionFullName} (%s{path}) is not ReadyToRun-compiled, so its COFF machine 0x%04X{uint16 machine} does not say which OS its native runtime was built for, and PawPrint cannot tell which native runtime executes its run; every shipped runtime pack's CoreLib is ReadyToRun-compiled for its target"
        | Some _ ->

        match ofCoreLibMachine machine with
        | Some native -> native
        | None ->
            failwith
                $"CoreLib %s{corelib.DefinitionFullName} (%s{path}) carries COFF machine 0x%04X{uint16 machine}, which names neither x64 nor Arm64 under any OS override CoreCLR defines, so PawPrint cannot tell which native runtime executes its run"
