namespace WoofWare.PawPrint

open System.Reflection.Metadata
open System.Reflection.PortableExecutable

/// <summary>
/// The processor architecture <c>TranslatePEToArchitectureType</c> finds for an image built for
/// one machine: its <c>PEKIND</c> other than <c>peMSIL</c>.
/// </summary>
[<RequireQualifiedAccess>]
type ImageArchitecture =
    /// <c>peI386</c>.
    | X86
    /// <c>peAMD64</c>.
    | X64
    /// <c>peARM</c>.
    | Arm
    /// <c>peARM64</c>.
    | Arm64

/// <summary>
/// Why CoreCLR will not load an image for execution. After the first, the cases are in the order
/// CoreCLR checks them: three when its binder takes up the image
/// (<c>BINDER_SPACE::Assembly::Init</c>), two when the runtime creates the assembly
/// (<c>PEAssembly::ValidateForExecution</c>), and one when it creates the assembly's module. All
/// run for every image CoreCLR loads for execution: the entry assembly, an assembly a reference
/// binds to, and one loaded by name or from a stream.
/// </summary>
[<RequireQualifiedAccess>]
type ImageRefusal =
    /// <summary>
    /// The image is not IL-only (<c>PEDecoder::IsILOnly</c>: its COR header lacks
    /// <c>COMIMAGE_FLAGS_ILONLY</c> and it has no ReadyToRun header), so it holds native code,
    /// as a C++/CLI image does. CoreCLR runs such images on Windows alone. Where it refuses one
    /// on Unix depends on how the image is loaded (before the binder looks at it, when it comes
    /// from a stream), and PawPrint, which runs IL alone, refuses it before anything else.
    /// </summary>
    | NotILOnly of PEImageHeaders
    /// <summary>
    /// <c>TranslatePEToArchitectureType</c> finds no processor architecture for these headers: a
    /// PE32+ image marked 32-bit-required, or a machine CoreCLR does not know, as is the machine of
    /// ReadyToRun code compiled from platform-specific IL for another OS's native runtime. CoreCLR
    /// raises <c>BadImageFormatException</c> (<c>COR_E_BADIMAGEFORMAT</c>).
    /// </summary>
    | NoArchitecture of PEImageHeaders
    /// <summary>
    /// The manifest's flags set a content type (a bit of <c>afContentType_Mask</c>, 0xE00): the
    /// WindowsRuntime one and every reserved one alike. CoreCLR raises
    /// <c>FileLoadException</c> (<c>FUSION_E_INVALID_NAME</c>, "The given assembly name was
    /// invalid").
    /// </summary>
    | ContentType of manifestFlags : int
    /// <summary>
    /// The image is built for one machine (it is marked 32-bit-required, names a machine other
    /// than I386, or is ReadyToRun code compiled from IL that was not platform-neutral), and its
    /// architecture is not that of the process's native runtime (<c>IsValidArchitecture</c>), so
    /// CoreCLR does not load it in this process. Which exception it raises depends on how the load
    /// arose: loading the image from a stream raises <c>FileLoadException</c>
    /// (<c>CLR_E_BIND_ARCHITECTURE_MISMATCH</c>).
    /// </summary>
    | MachineSpecific of
        architecture : ImageArchitecture *
        headers : PEImageHeaders *
        processRuntime : NativeRuntimeMachine
    /// <summary>
    /// The manifest carries an attribute whose type is named
    /// <c>System.Runtime.CompilerServices.ReferenceAssemblyAttribute</c>, found as CoreCLR's
    /// <c>GetCustomAttributeByName</c> finds it (<see cref="NamedAttribute.ofAssembly"/>), whichever
    /// assembly defines it. CoreCLR raises <c>BadImageFormatException</c>
    /// (<c>COR_E_LOADING_REFERENCE_ASSEMBLY</c>, "Cannot load a reference assembly for
    /// execution.").
    /// </summary>
    | ReferenceAssembly
    /// <summary>
    /// The manifest's processor architecture is <c>afPA_NoPlatform</c> (0x70 under
    /// <c>afPA_FullMask</c>, 0xF0). CoreCLR raises <c>BadImageFormatException</c>
    /// (<c>COR_E_BADIMAGEFORMAT</c>).
    /// </summary>
    | NoPlatform of manifestFlags : int
    /// <summary>
    /// The image is ReadyToRun code compiled from platform-specific IL, and its COFF machine is not
    /// the process's <c>IMAGE_FILE_MACHINE_NATIVE_NI</c>, as code compiled for Windows is not on
    /// Unix even when its architecture is the process's. Creating the module initialises that code
    /// (<c>ReadyToRunInfo::Initialize</c>), and CoreCLR raises <c>BadImageFormatException</c>
    /// (<c>COR_E_BADIMAGEFORMAT</c>) rather than run native code it cannot use.
    /// </summary>
    /// <remarks>
    /// CoreCLR refuses ReadyToRun code compiled from platform-neutral IL for another native
    /// runtime there too, which PawPrint does not yet refuse. CoreCLR skips the check for a module
    /// in a collectible context and when ReadyToRun is disabled (<c>DOTNET_ReadyToRun=0</c>, an
    /// exclusion list, or a profiler that disables native images); PawPrint models neither, and
    /// refuses.
    /// </remarks>
    | ReadyToRunForOtherRuntime of headers : PEImageHeaders * processRuntime : NativeRuntimeMachine

    override this.ToString () : string =
        match this with
        | ImageRefusal.NotILOnly headers ->
            $"an image that is not IL-only (COR flags %O{headers.CorFlags}), whose native code CoreCLR does not run on Unix and PawPrint cannot run"
        | ImageRefusal.NoArchitecture headers ->
            $"an image of no processor architecture (machine %O{headers.Machine}, PE32+ %b{headers.IsPE32Plus}, COR flags %O{headers.CorFlags}), which CoreCLR refuses to load with BadImageFormatException (COR_E_BADIMAGEFORMAT)"
        | ImageRefusal.ContentType flags ->
            $"an image whose manifest flags 0x%08X{flags} set a content type, which CoreCLR refuses to load with FileLoadException (FUSION_E_INVALID_NAME)"
        | ImageRefusal.MachineSpecific (architecture, headers, processRuntime) ->
            $"an image built for %O{architecture} (machine %O{headers.Machine}, PE32+ %b{headers.IsPE32Plus}, COR flags %O{headers.CorFlags}, ReadyToRun %O{headers.ReadyToRunHeader}), which CoreCLR does not load in a process whose native runtime is %O{processRuntime}"
        | ImageRefusal.ReferenceAssembly ->
            "a reference assembly, which CoreCLR refuses to load for execution with BadImageFormatException (COR_E_LOADING_REFERENCE_ASSEMBLY)"
        | ImageRefusal.ReadyToRunForOtherRuntime (headers, processRuntime) ->
            $"an image whose platform-specific ReadyToRun code is compiled for machine %O{headers.Machine}, not for the process's native runtime %O{processRuntime}, which CoreCLR refuses to load for execution with BadImageFormatException (COR_E_BADIMAGEFORMAT)"
        | ImageRefusal.NoPlatform flags ->
            $"an image whose manifest flags 0x%08X{flags} mark it NoPlatform, which CoreCLR refuses to load for execution with BadImageFormatException (COR_E_BADIMAGEFORMAT)"

/// Whether CoreCLR would load an image for execution, which every loader must ask of each image
/// it reads before running anything from it.
[<RequireQualifiedAccess>]
module ImageAdmission =

    /// What `TranslatePEToArchitectureType` makes of an image's PE kind and machine.
    [<RequireQualifiedAccess>]
    type private Architecture =
        /// `peMSIL`, which every process loads.
        | Neutral
        /// Every other `PEKIND`, which a process of that architecture alone loads.
        | Specific of ImageArchitecture
        /// `ERROR_BAD_FORMAT`, in every process.
        | Invalid

    /// `TranslatePEToArchitectureType` of what `PEDecoder::GetPEKindAndMachine` reports in a
    /// process whose native runtime is `native`.
    let private architecture (native : NativeRuntimeMachine) (headers : PEImageHeaders) : Architecture =
        // CorPEKind, corhdr.h.
        let peILonly = 0x1
        let pe32BitRequired = 0x2
        let pe32Plus = 0x4

        let has (bit : int) (kind : int) : bool = kind &&& bit <> 0

        let reported =
            PEKindAndMachine.ofHeaders headers |> PEKindAndMachine.onNativeRuntime native

        let kind = reported.PEKind

        let machine =
            LanguagePrimitives.EnumOfValue<uint16, Machine> (uint16 reported.Machine)

        if
            has peILonly kind
            && not (has pe32Plus kind)
            && not (has pe32BitRequired kind)
            && machine = Machine.I386
        then
            Architecture.Neutral
        elif has pe32Plus kind then
            if has pe32BitRequired kind then
                Architecture.Invalid
            elif machine = Machine.Arm64 then
                Architecture.Specific ImageArchitecture.Arm64
            elif machine = Machine.Amd64 then
                Architecture.Specific ImageArchitecture.X64
            else
                Architecture.Invalid
        elif machine = Machine.I386 then
            Architecture.Specific ImageArchitecture.X86
        elif machine = Machine.ArmThumb2 then
            Architecture.Specific ImageArchitecture.Arm
        else
            Architecture.Invalid

    /// <summary>
    /// Whether <paramref name="assembly"/>'s image is platform-neutral in a process whose native
    /// runtime is <paramref name="native"/>: its <c>PEKIND</c> is <c>peMSIL</c>, so that a request
    /// for the MSIL architecture matches it, and one for any machine's does not.
    /// </summary>
    let isPlatformNeutral (native : NativeRuntimeMachine) (assembly : DumpedAssembly) : bool =
        match architecture native assembly.PEImageHeaders with
        | Architecture.Neutral -> true
        | Architecture.Specific _
        | Architecture.Invalid -> false

    /// `IsValidArchitecture`: whether a process whose native runtime is `native` loads an image of
    /// `architecture`.
    let private isProcessArchitecture (native : NativeRuntimeMachine) (architecture : ImageArchitecture) : bool =
        match architecture, native.Architecture with
        | ImageArchitecture.X64, NativeArchitecture.X64
        | ImageArchitecture.Arm64, NativeArchitecture.Arm64 -> true
        | ImageArchitecture.X86, _
        | ImageArchitecture.Arm, _
        | ImageArchitecture.X64, NativeArchitecture.Arm64
        | ImageArchitecture.Arm64, NativeArchitecture.X64 -> false

    /// <summary>
    /// Why CoreCLR would refuse to load <paramref name="assembly"/> for execution in a process whose
    /// native runtime is <paramref name="native"/>, or <c>None</c> if it would load it there.
    /// </summary>
    let refusal (native : NativeRuntimeMachine) (assembly : DumpedAssembly) : ImageRefusal option =
        let headers = assembly.PEImageHeaders

        let manifestFlags =
            int (assembly.PeReader.GetMetadataReader().GetAssemblyDefinition().Flags)

        let isReferenceAssembly () : bool =
            not
                (NamedAttribute.ofAssembly "System.Runtime.CompilerServices.ReferenceAssemblyAttribute" assembly)
                    .IsEmpty

        if
            not (headers.CorFlags.HasFlag CorFlags.ILOnly)
            && headers.ReadyToRunHeader.IsNone
        then
            Some (ImageRefusal.NotILOnly headers)
        else

        match architecture native headers with
        | Architecture.Invalid -> Some (ImageRefusal.NoArchitecture headers)
        | Architecture.Neutral
        | Architecture.Specific _ when manifestFlags &&& 0xE00 <> 0 -> Some (ImageRefusal.ContentType manifestFlags)
        | Architecture.Specific specific when not (isProcessArchitecture native specific) ->
            Some (ImageRefusal.MachineSpecific (specific, headers, native))
        | Architecture.Neutral
        | Architecture.Specific _ ->
            if isReferenceAssembly () then
                Some ImageRefusal.ReferenceAssembly
            elif manifestFlags &&& 0xF0 = 0x70 then
                Some (ImageRefusal.NoPlatform manifestFlags)
            else

            match headers.ReadyToRunHeader with
            // `READYTORUN_FLAG_PLATFORM_NEUTRAL_SOURCE` clear, and `PEDecoder::IsNativeMachineFormat`
            // false.
            | Some readyToRun when readyToRun.Flags &&& 1u = 0u && headers.Machine <> native.NativeImage ->
                Some (ImageRefusal.ReadyToRunForOtherRuntime (headers, native))
            | _ -> None

    /// <summary>
    /// Fail unless CoreCLR would load <paramref name="assembly"/> for execution in a process whose
    /// native runtime is <paramref name="native"/> (<see cref="refusal"/>). <paramref name="image"/>
    /// names it in the failure.
    /// </summary>
    let require (native : NativeRuntimeMachine) (image : string) (assembly : DumpedAssembly) : unit =
        match refusal native assembly with
        | None -> ()
        | Some refusal ->
            // CoreCLR raises these in the guest, from wherever the load happens: when it
            // compiles the first method that needs the assembly, for one a reference names.
            failwith
                $"TODO: %s{image} is %O{refusal}. PawPrint does not raise that exception in the guest, so it refuses the image instead"
