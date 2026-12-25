namespace WoofWare.PawPrint

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open Microsoft.Extensions.Logging

/// <summary>
/// The version a load request asked for, as CoreCLR's binder sees it.
/// </summary>
/// <remarks>
/// <c>AssemblyName.Version</c> carries <c>int</c> components, and the managed side narrows each
/// to <c>uint16</c> on the way into <c>AssemblyNative_InternalLoad</c>, writing <c>0xFFFF</c>
/// for a component the request left out (<c>NativeAssemblyNameParts.SetVersion</c>). A
/// <c>Version=10.0</c> request therefore arrives as <c>10.0.65535.65535</c>, and a failure to
/// bind it is reported under that spelling too -- measured on .NET 10: <c>Version=99.1</c> fails
/// as <c>'..., Version=99.1.65535.65535, ...'</c>.
/// </remarks>
type RequestedAssemblyVersion =
    {
        Major : uint16
        Minor : uint16
        Build : uint16
        Revision : uint16
    }

[<RequireQualifiedAccess>]
module RequestedAssemblyVersion =
    /// The component value that means "not specified".
    [<Literal>]
    let Unspecified = 0xFFFFus

    /// <summary>
    /// The version the binder compares, as <c>AssemblySpec::PopulateAssemblyNameData</c> hands it
    /// over: the requested components when the major was given, and <c>0.0.0.0</c> otherwise.
    /// </summary>
    /// <remarks>
    /// So an unversioned request does not match an assembly whose own major is <c>65535</c>,
    /// which a found component of that value, being "unspecified", never satisfies.
    /// </remarks>
    let forBinding (v : RequestedAssemblyVersion) : RequestedAssemblyVersion =
        if v.Major = Unspecified then
            {
                Major = 0us
                Minor = 0us
                Build = 0us
                Revision = 0us
            }
        else
            v

    /// The `System.Version` the display name prints: every component verbatim, so an unspecified
    /// one shows as `65535`.
    let toVersion (v : RequestedAssemblyVersion) : Version =
        Version (int v.Major, int v.Minor, int v.Build, int v.Revision)

/// <summary>
/// The processor architecture an assembly name asks for, as CoreCLR reads the
/// <c>afPA_Mask</c> field (0x70) of its flags: the values <c>GetProcessorArchitectureFromAssemblyFlags</c>
/// can answer.
/// </summary>
[<RequireQualifiedAccess>]
type RequestedArchitecture =
    /// The field is zero: the name asks for no architecture.
    | Unspecified
    /// <c>peMSIL</c>, which a platform-neutral image matches.
    | Msil
    /// <c>peI386</c>.
    | X86
    /// <c>peAMD64</c>.
    | Amd64

[<RequireQualifiedAccess>]
module RequestedArchitecture =
    /// <summary>
    /// <c>GetProcessorArchitectureFromAssemblyFlags</c> of <paramref name="flags"/>.
    /// </summary>
    /// <remarks>
    /// The field's values run MSIL/x86/IA64/AMD64/ARM/ARM64/NoPlatform, but CoreCLR bit-*tests* it
    /// in priority order (<c>flags &amp; afPA_MSIL</c>, then <c>flags &amp; afPA_x86</c>, …), so
    /// overlapping values fall through to whichever name is tested first. The mapping that results
    /// is therefore not the one the field names suggest, and is reproduced rather than corrected
    /// because it is what a guest observes:
    ///
    /// <code>
    /// field   0x10  0x20  0x30  0x40  0x50  0x60  0x70
    /// name    MSIL  x86   IA64  AMD64 ARM   ARM64 NoPlatform
    /// answer  MSIL  x86   MSIL  AMD64 MSIL  x86   MSIL
    /// </code>
    ///
    /// So IA64 and ARM64, though CoreCLR tests for them, are never answered. Confirmed on the real
    /// runtime for all seven, not read off alone.
    /// </remarks>
    let ofFlags (flags : int) : RequestedArchitecture =
        if flags &&& 0x10 <> 0 then RequestedArchitecture.Msil
        elif flags &&& 0x20 <> 0 then RequestedArchitecture.X86
        // CoreCLR's tests for `afPA_IA64` (0x30) and `afPA_ARM64` (0x60) each share a bit with one
        // above, so neither can be the first to match.
        elif flags &&& 0x40 <> 0 then RequestedArchitecture.Amd64
        else RequestedArchitecture.Unspecified

/// <summary>
/// What of a request to bind an assembly decides the binding, once the request has been admitted: a
/// guest's `Assembly.Load` or assembly-qualified `Type.GetType`, or a reference in an assembly's
/// metadata.
/// </summary>
/// <remarks>
/// The rest of the request reaches only the display name a failure reports. Its public key token
/// is never consulted -- measured on .NET 10, `PublicKeyToken=0000000000000000` still binds the
/// framework's `System.Security.Claims` -- and an admitted request's culture is neutral.
/// </remarks>
type AssemblyLoadRequest =
    {
        /// Compared to a candidate's simple name ignoring case, as the binder keys its
        /// trusted-platform-assemblies table: measured on .NET 10, `system.security.claims`
        /// binds the framework's `System.Security.Claims`.
        SimpleName : string
        Version : RequestedAssemblyVersion
        Architecture : RequestedArchitecture
    }

[<RequireQualifiedAccess>]
type AssemblyBindResult =
    /// The load context with the assembly registered, and the canonical instance for its
    /// definition identity.
    | Bound of LoadedAssemblies * DumpedAssembly
    /// Nothing PawPrint can see answers to the request. CoreCLR reports this as
    /// `FileNotFoundException` whether the name was unknown altogether or known only at a
    /// lower version than asked for.
    | NotFound

/// <summary>
/// Binding an assembly by name, as CoreCLR's default load context does it, whether a guest built the
/// name at run time or an assembly's metadata holds it.
/// </summary>
[<RequireQualifiedAccess>]
module AssemblyBinding =

    /// <summary>
    /// <c>AssemblyBinderCommon::IsCompatibleAssemblyVersion</c>: may a request for
    /// <paramref name="requested"/> be satisfied by an assembly versioned
    /// <paramref name="found"/>?
    /// </summary>
    /// <remarks>
    /// Component by component from the major: a request that leaves a component out is
    /// satisfied whatever the rest of the found version is; a request for more than was found
    /// is not; a request for less is, regardless of the lesser-order components; and equal
    /// components defer to the next. A found component of <c>65535</c> is itself "unspecified",
    /// and a specific request for that component fails against it.
    ///
    /// Measured on .NET 10 against the framework's <c>10.0.0.0</c>: <c>Version=4.0.0.0</c> and
    /// <c>Version=10.0</c> bind, <c>Version=99.0.0.0</c> and <c>Version=99.1</c> do not.
    /// </remarks>
    let isCompatibleVersion (requested : RequestedAssemblyVersion) (found : Version) : bool =
        let foundComponent (c : int) : uint16 =
            if c < 0 || c > 0xFFFF then
                failwith
                    $"isCompatibleVersion: found version %O{found} has a component outside the manifest's USHORT column"

            uint16 c

        let rec go (pairs : (uint16 * uint16) list) : bool =
            match pairs with
            | [] -> true
            | (req, fnd) :: rest ->
                if req = RequestedAssemblyVersion.Unspecified then
                    true
                elif fnd = RequestedAssemblyVersion.Unspecified || req > fnd then
                    false
                elif req < fnd then
                    true
                else
                    go rest

        go
            [
                requested.Major, foundComponent found.Major
                requested.Minor, foundComponent found.Minor
                requested.Build, foundComponent found.Build
                requested.Revision, foundComponent found.Revision
            ]

    /// `BaseAssemblySpec::IsCoreLib`, the runtime's "rather loose idea of a reference to
    /// CoreLib": the simple name is CoreLib's own — alone, or with a comma-led suffix, which is
    /// how an `AssemblyName` whose `Name` field holds a whole display string arrives — or it is
    /// CoreLib's file-name spelling exactly, all ignoring case. Nothing else in the spec is
    /// consulted. Measured on .NET 10: `System.Private.CoreLib,garbage` answers the system
    /// assembly, and `System.Private.CoreLib.dll,x` does not.
    let isCoreLibName (simpleName : string) : bool =
        let coreLib = "System.Private.CoreLib"

        String.Equals (simpleName, coreLib + ".dll", StringComparison.OrdinalIgnoreCase)
        || (simpleName.StartsWith (coreLib, StringComparison.OrdinalIgnoreCase)
            && (simpleName.Length = coreLib.Length || simpleName.[coreLib.Length] = ','))

    /// Is every character of <paramref name="name"/> in ASCII?
    let isAscii (name : string) : bool =
        name |> Seq.forall (fun c -> c <= '\u007F')

    /// <summary>
    /// Might CoreCLR's case-insensitive comparison of simple names, which folds character by
    /// character by rules of its own, disagree with an ordinal comparison ignoring case about
    /// whether <paramref name="candidate"/> and <paramref name="request"/> are the same name?
    /// </summary>
    /// <remarks>
    /// Only if they have the same length (the folding is per character) and differ where one of them
    /// is not ASCII (between two ASCII characters the rules agree), and nowhere that the rules agree
    /// they differ. Conservative: it says yes to pairs the rules may still tell apart, so that a caller
    /// refusing on it refuses every pair they don't.
    /// </remarks>
    let mayFoldToSameName (candidate : string) (request : string) : bool =
        let undecided (a : char) (b : char) : bool =
            a <> b && (a > '\u007F' || b > '\u007F')

        let mayFold (a : char) (b : char) : bool =
            undecided a b || Char.ToUpperInvariant a = Char.ToUpperInvariant b

        candidate.Length = request.Length
        && Seq.forall2 mayFold candidate request
        && Seq.exists2 undecided candidate request

    /// <summary>
    /// <c>BINDER_SPACE::AssemblyName::IsNeutralCulture</c>: a culture never set, the empty
    /// culture, and the name <c>neutral</c> in any case all name the neutral culture.
    /// </summary>
    let isNeutralCulture (culture : string option) : bool =
        match culture with
        | None -> true
        | Some culture ->
            culture = ""
            || String.Equals (culture, "neutral", StringComparison.OrdinalIgnoreCase)

    /// The names <see cref="isCoreLibSatellite"/> takes for CoreLib's satellite.
    let private isCoreLibSatelliteName (simpleName : string) : bool =
        let satellite = "System.Private.CoreLib.resources"

        simpleName.StartsWith (satellite, StringComparison.OrdinalIgnoreCase)
        && (simpleName.Length = satellite.Length || simpleName.[satellite.Length] = ',')

    /// <summary>
    /// <c>BaseAssemblySpec::IsCoreLibSatellite</c>: a simple name of
    /// <c>System.Private.CoreLib.resources</c>, alone or with a comma-led suffix, ignoring case,
    /// whose key-or-token blob is byte for byte <paramref name="coreLibPublicKey"/>. CoreCLR binds
    /// such a request by a path of its own rather than by the binder.
    /// </summary>
    /// <remarks>
    /// The blob is compared whatever <c>afPublicKey</c> says, so CoreLib's full key handed over
    /// as a token counts too.
    /// </remarks>
    let isCoreLibSatellite (simpleName : string) (publicKeyOrToken : byte[] option) (coreLibPublicKey : byte[]) : bool =
        match publicKeyOrToken with
        | Some blob -> isCoreLibSatelliteName simpleName && blob = coreLibPublicKey
        | None -> false

    /// <summary>
    /// Why PawPrint will not bind a request whose <c>AssemblyNameFlags</c> word is
    /// <paramref name="flags"/>, or <c>None</c> if it will.
    /// </summary>
    /// <remarks>
    /// <c>afPublicKey</c> (0x1) is admitted, which says whether the blob is a key or a token and has
    /// been dealt with by the time a token is in hand, and so is <c>afPA_Mask</c> (0x70), which is
    /// the request's <see cref="RequestedArchitecture"/>. A content type is refused because on
    /// .NET 10 a WindowsRuntime request misses whatever it names, and poisons the binder's failure
    /// cache for later requests of the same name, version, culture and token -- a cache PawPrint
    /// does not model; .NET 11 ignores it, which is not modelled either. <c>Retargetable</c> or
    /// anything else is refused because what the binder makes of it has not been measured.
    /// </remarks>
    let unsupportedFlags (flags : int) : string option =
        let afPublicKey = 0x1
        let afPAMask = 0x70
        let others = flags &&& ~~~(afPublicKey ||| afPAMask)

        if others = 0 then
            None
        else
            Some
                $"AssemblyNameFlags 0x%08X{flags} set bits 0x%08X{others} beyond the public-key bit and the processor architecture"

    /// <summary>
    /// Bind <paramref name="request"/> the way <c>AssemblyNative_InternalLoad</c> does in the
    /// default load context, once a CoreLib-named request (<see cref="isCoreLibName"/>) has been
    /// answered with the system assembly and the request has been admitted: an assembly already
    /// loaded under that simple name answers if its version satisfies the request (and misses
    /// otherwise), and failing that the runtime directories are probed.
    /// </summary>
    /// <remarks>
    /// The caller must admit a neutral culture and no content type, and handle CoreLib and its
    /// satellite before calling here.
    ///
    /// CoreCLR remembers both the requests that bound and those that failed, and consults both
    /// before binding again. Neither is modelled, because neither is observable for the requests
    /// this answers: the runtime directories do not change during a run and a loaded assembly is
    /// never unloaded, so binding afresh gives the answer the cache would, except after a miss
    /// whose cause the failure cache's key leaves out. That key is the name, version, culture and
    /// token, so there are two such causes. On .NET 10 one is a content type, which
    /// the caller does not admit. The other is a processor architecture, which this
    /// function refuses when an assembly answers to the rest of the request and the architecture
    /// might exclude it. When nothing answers to the rest of the request, the architecture is not
    /// the cause: the request without it misses too.
    /// </remarks>
    let tryBind
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (request : AssemblyLoadRequest)
        (assemblies : LoadedAssemblies)
        : AssemblyBindResult
        =
        // `DefaultAssemblyBinder::BindAssemblyByNameWorker` asserts the same on its side.
        System.Diagnostics.Debug.Assert (not (isCoreLibName request.SimpleName))

        // A simple name is a name, not a path: a separator in it, or a rooted one, is a miss
        // (measured on .NET 10: `/tmp/target`, `../target` and `a/b` are each reported not
        // found), and the probe below must never see one, since `Path.Combine` would follow it
        // out of the runtime directories.
        let isPathLike (segment : string) : bool =
            segment.IndexOfAny [| '/' ; '\\' |] >= 0 || Path.IsPathRooted segment

        if isPathLike request.SimpleName then
            AssemblyBindResult.NotFound
        else

        let describe = $"binding '%s{request.SimpleName}'"

        let sameName (candidate : DumpedAssembly) : bool =
            String.Equals (candidate.Name.Name, request.SimpleName, StringComparison.OrdinalIgnoreCase)

        // An admitted request asks for the neutral culture, so a candidate that declares a culture
        // is a satellite and does not answer to it. A manifest may spell the neutral culture out.
        // Use the raw column: AssemblyName normalises `C` and `und` to empty on ICU hosts.
        let isNeutral (candidate : DumpedAssembly) : bool =
            isNeutralCulture (Some candidate.CultureName)

        // A manifest name outside ASCII may fold to the request under CoreCLR's rules, where the
        // comparisons below cannot tell. Whether CoreCLR would load a probed image at all, the probe
        // has asked (`ImageAdmission.require`).
        let requireUnfoldedName (candidate : DumpedAssembly) : unit =
            if mayFoldToSameName candidate.Name.Name request.SimpleName then
                failwith
                    $"TODO: %s{describe} found %s{candidate.DefinitionFullName}, whose simple name is not ASCII and which CoreCLR's case folding may equate with the request; that folding is not modelled"

        let foundVersion (candidate : DumpedAssembly) : Version =
            match candidate.Name.Version with
            | null ->
                failwith
                    $"AssemblyBinding.tryBind: %s{candidate.DefinitionFullName} has no version, but every manifest row has one"
            | version -> version

        // CoreCLR's binder never consults a dynamic assembly, so one neither answers a request
        // nor shadows an image on disk.
        let loaded =
            assemblies.DefinitionNamesInLoadOrder
            |> Seq.filter (assemblies.IsDynamic >> not)
            |> Seq.map assemblies.ByDefinitionName
            |> List.ofSeq

        // `candidate` answers to the rest of the request. CoreCLR's binder misses on an architecture
        // that is not the process's (`IsValidArchitecture`) before it looks for anything, and on one
        // that is not a probed image's (`TestCandidateRefMatchesDef`), but does not compare it with
        // that of an assembly already loaded. MSIL is every process's, so MSIL against a
        // platform-neutral image binds whichever of the two the candidate is.
        let requireMatchingArchitecture (candidate : DumpedAssembly) : unit =
            match request.Architecture with
            | RequestedArchitecture.Unspecified -> ()
            | RequestedArchitecture.Msil when ImageAdmission.isPlatformNeutral assemblies.NativeRuntime candidate -> ()
            | RequestedArchitecture.Msil
            | RequestedArchitecture.X86
            | RequestedArchitecture.Amd64 ->
                failwith
                    $"TODO: %s{describe} for the processor architecture %O{request.Architecture} found %s{candidate.DefinitionFullName}, which CoreCLR may not bind for that architecture; such a miss poisons CoreCLR's failure cache for the same request without the architecture, which is not modelled"

        match
            loaded
            |> List.tryFind (fun candidate -> mayFoldToSameName candidate.Name.Name request.SimpleName)
        with
        | Some candidate ->
            failwith
                $"TODO: %s{describe} with %s{candidate.DefinitionFullName} loaded, whose simple name is not ASCII and which CoreCLR's case folding may equate with the request; that folding is not modelled"
        | None -> ()

        let alreadyLoaded =
            loaded
            |> List.tryFind (fun candidate -> sameName candidate && isNeutral candidate)

        match alreadyLoaded with
        | Some candidate ->
            // "Can't give higher version than already bound" (assemblybindercommon.cpp): the
            // context holds one assembly per simple name, so an incompatible one is a miss
            // rather than a reason to probe for another.
            // A caller may have built the load context from images no probe has read.
            ImageAdmission.require assemblies.NativeRuntime candidate.DefinitionFullName candidate
            requireUnfoldedName candidate

            if isCompatibleVersion (RequestedAssemblyVersion.forBinding request.Version) (foundVersion candidate) then
                requireMatchingArchitecture candidate
                AssemblyBindResult.Bound (assemblies, candidate)
            else
                AssemblyBindResult.NotFound
        | None ->

        // CoreCLR's map of trusted platform assemblies compares simple names ignoring case by
        // its own folding, where `AssemblyProbe` compares file names ordinally ignoring case, so
        // a non-ASCII file name may answer the request on CoreCLR and not here. Check each
        // directory before probing it: an unopenable match, such as a dangling symlink, leaves
        // later directories able to decide the bind.
        let probed =
            dotnetRuntimeDirs
            |> Seq.map AssemblyProbe.runtimeDirPath
            |> Seq.tryPick (fun dir ->
                let stems =
                    try
                        Directory.EnumerateFiles dir
                        |> Seq.map Path.GetFileName
                        |> Seq.filter (fun name -> name.EndsWith (".dll", StringComparison.OrdinalIgnoreCase))
                        |> Seq.map (fun name -> name.Substring (0, name.Length - ".dll".Length))
                        |> List.ofSeq
                    with :? DirectoryNotFoundException ->
                        []

                match stems |> List.tryFind (fun stem -> mayFoldToSameName stem request.SimpleName) with
                | Some stem ->
                    failwith
                        $"TODO: %s{describe} with %s{dir} holding %s{stem}.dll, whose name is not ASCII and which CoreCLR's case folding may equate with the request; that folding is not modelled"
                | None ->
                    AssemblyProbe.tryReadFromRuntimeDirs
                        loggerFactory
                        assemblies.NativeRuntime
                        [ dir ]
                        request.SimpleName
            )

        match probed with
        | None -> AssemblyBindResult.NotFound
        | Some read ->
            // CoreCLR initialises the image before it compares identities, so an image it
            // cannot load fails as such whatever its manifest says, as the probe has made it.
            requireUnfoldedName read

            // The file was chosen by its name; the *manifest* must agree
            // (`TestCandidateRefMatchesDef`): `Alias.dll` declaring itself `Real` does not
            // answer to `Alias`, and a file declaring a culture does not answer a neutral request.
            if not (sameName read && isNeutral read) then
                AssemblyBindResult.NotFound
            elif
                not (isCompatibleVersion (RequestedAssemblyVersion.forBinding request.Version) (foundVersion read))
            then
                AssemblyBindResult.NotFound
            else

            requireMatchingArchitecture read

            // Definition identity is the load context's key, so it cannot hold both images.
            // Refuse the collision before canonicalisation could return the dynamic one.
            if assemblies.IsDynamic read.DefinitionFullName then
                failwith
                    $"TODO: %s{describe} found %s{read.DefinitionFullName} on disk, but a dynamic assembly already holds that definition identity; the load context cannot represent both assemblies"

            let assemblies = assemblies.WithLoadedAssembly read
            AssemblyBindResult.Bound (assemblies, assemblies.ByDefinitionName read.DefinitionFullName)

    /// <summary>
    /// Bind <paramref name="reference"/>, which the load context does not resolve
    /// (<c>LoadedAssemblies.TryResolveReference</c>), and record what it bound, so that the load
    /// context resolves it from then on.
    /// </summary>
    /// <remarks>
    /// CoreCLR binds such a reference as it does a guest's request for the same name
    /// (<see cref="tryBind"/>): the assembly may be newer than the reference asks for, but not older,
    /// and its public key token does not matter. So the .NET Framework compatibility facades, which
    /// ask for <c>Version=0.0.0.0</c>, bind whatever is there. A reference to CoreLib, by any of the
    /// names CoreCLR takes for it (<see cref="isCoreLibName"/>), binds it whatever else it asks for.
    ///
    /// Fails on a reference which names CoreLib's satellite or a culture, or sets a content type, none
    /// of which a compiler emits for code; and on one which asks for a processor architecture that the
    /// assembly found may not suit.
    /// </remarks>
    let tryBindReference
        (loggerFactory : ILoggerFactory)
        (dotnetRuntimeDirs : AssemblySource)
        (reference : WoofWare.PawPrint.AssemblyReference)
        (assemblies : LoadedAssemblies)
        : AssemblyBindResult
        =
        let simpleName = reference.Name.Name
        let coreLib = "System.Private.CoreLib"

        // `isCoreLibName` and `isCoreLibSatelliteName` compare ASCII names as CoreCLR does. Whatever
        // follows a comma does not matter to them.
        let upToComma = simpleName.Split(',').[0]

        if
            [ coreLib ; coreLib + ".dll" ; coreLib + ".resources" ]
            |> List.exists (mayFoldToSameName upToComma)
        then
            failwith
                $"TODO: %s{reference.ReferencingAssemblyFullName} references %s{reference.FullName}, whose simple name is not ASCII and which CoreCLR's case folding may take for CoreLib; that folding is not modelled"

        let bound =
            if isCoreLibName simpleName then
                let loaded =
                    assemblies.DefinitionNamesInLoadOrder
                    |> Seq.filter (assemblies.IsDynamic >> not)
                    |> Seq.map assemblies.ByDefinitionName
                    |> Seq.tryFind (fun candidate -> candidate.Name.Name = coreLib)

                match loaded with
                | Some loaded ->
                    // A caller may have built the load context from images no probe has read.
                    ImageAdmission.require assemblies.NativeRuntime loaded.DefinitionFullName loaded
                    AssemblyBindResult.Bound (assemblies, loaded)
                | None ->

                match
                    AssemblyProbe.tryReadFromRuntimeDirs
                        loggerFactory
                        assemblies.NativeRuntime
                        dotnetRuntimeDirs
                        coreLib
                with
                | None -> AssemblyBindResult.NotFound
                | Some read -> AssemblyBindResult.Bound (assemblies, read)
            else

            // CoreCLR also asks that the reference hold CoreLib's whole public key, and binds any other
            // as it would another name.
            if isCoreLibSatelliteName simpleName then
                failwith
                    $"TODO: %s{reference.ReferencingAssemblyFullName} references %s{reference.FullName}, which may be CoreLib's own satellite; CoreCLR binds that by a path of its own (BaseAssemblySpec::IsCoreLibSatellite), which is not modelled"

            if not (isNeutralCulture (Some reference.CultureName)) then
                failwith
                    $"TODO: %s{reference.ReferencingAssemblyFullName} references %s{reference.FullName}, which names the culture '%s{reference.CultureName}'; satellite binding is not modelled"

            let contentType = reference.Flags &&& AssemblyFlags.ContentTypeMask

            if contentType <> enum<AssemblyFlags> 0 then
                failwith
                    $"TODO: %s{reference.ReferencingAssemblyFullName} references %s{reference.FullName} with the content type %O{contentType}, which .NET versions bind differently"

            let request : AssemblyLoadRequest =
                {
                    SimpleName = simpleName
                    Version =
                        {
                            Major = uint16 reference.Version.Major
                            Minor = uint16 reference.Version.Minor
                            Build = uint16 reference.Version.Build
                            Revision = uint16 reference.Version.Revision
                        }
                    Architecture = RequestedArchitecture.ofFlags (int reference.Flags)
                }

            tryBind loggerFactory dotnetRuntimeDirs request assemblies

        match bound with
        | AssemblyBindResult.NotFound -> AssemblyBindResult.NotFound
        | AssemblyBindResult.Bound (assemblies, bound) ->
            assemblies.WithBoundReference reference bound |> AssemblyBindResult.Bound
