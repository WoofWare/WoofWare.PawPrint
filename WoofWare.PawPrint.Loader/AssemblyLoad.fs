namespace WoofWare.PawPrint

open System.Reflection
open System.Reflection.Metadata

/// Why a loader declined to bind an AssemblyReference.
type AssemblyLoadFailure =
    /// Nothing answers to the reference: an assembly of that name is loaded and is older than the
    /// reference asks for, or none is loaded and nowhere the loader is willing to look has one that is
    /// recent enough.
    | NoSuchAssembly of WoofWare.PawPrint.AssemblyReference

    /// The reference is not in the load context, and this loader is not permitted to read files
    /// to get it. Always a bug in the caller's reasoning about what has been loaded, never a
    /// fact about the world.
    | LoadingNotPermitted of WoofWare.PawPrint.AssemblyReference

    override this.ToString () : string =
        match this with
        | AssemblyLoadFailure.NoSuchAssembly reference ->
            $"Could not bind the reference %s{reference.FullName}: either a loaded assembly of that name is older than that, or none is loaded and no runtime dir has a readable %s{reference.Name.Name}.dll which is not"
        | AssemblyLoadFailure.LoadingNotPermitted reference ->
            let referencedIn = snd reference.Handle

            $"Assembly %s{reference.FullName}, referenced by %s{referencedIn.FullName}, is not loaded, and this context is not permitted to load it."

    /// The reference that did not bind, whichever way it failed to.
    member this.Reference : WoofWare.PawPrint.AssemblyReference =
        match this with
        | AssemblyLoadFailure.NoSuchAssembly reference
        | AssemblyLoadFailure.LoadingNotPermitted reference -> reference

/// A base type that is not declared where the reference to it leads, though every assembly on the way
/// bound.
type AbsentBaseType =
    {
        /// The definition full name of the assembly the reference is scoped to, which may forward to the
        /// one that was searched.
        Scope : string
        /// The reference's own namespace and name: those of a nested type, without the types enclosing
        /// it. With `Scope`, this is how CoreCLR's `TypeLoadException` names the base type.
        Namespace : string
        Name : string
        /// What the search did not find: the base type, or a type enclosing it.
        Miss : TypeResolutionMiss
    }

    override this.ToString () : string =
        $"base type is not declared where the metadata says: %O{this.Miss}"

/// <summary>
/// Why a type's base-type chain could not be walked to its end.
/// </summary>
/// <remarks>
/// These are different facts and the real runtime reports them differently, so a caller that
/// surfaces them to a guest must not collapse them: an unbindable assembly is a
/// <c>FileNotFoundException</c> that <c>RuntimeAssembly.GetTypeCore</c> catches when it was told
/// not to throw, whereas a base type absent from an assembly that did bind is a
/// <c>TypeLoadException</c> that escapes that catch and reaches the guest either way (measured
/// against .NET 10, at both <c>throwOnError</c> values). A circular chain is a
/// <c>TypeLoadException</c> which escapes it too, but naming a type that is declared (measured
/// against .NET 10 and 11, likewise).
/// </remarks>
type BaseChainFailure =
    /// A reference in the chain names an assembly the loader would not bind.
    | LoadFailed of AssemblyLoadFailure

    /// Every assembly in the chain bound, and one of them does not declare a base type the
    /// metadata says it does.
    | BaseTypeAbsent of AbsentBaseType

    /// The chain never ends, because a type in it derives from itself. The definition is the first
    /// one the walk reaches twice, which is the one CoreCLR's `TypeLoadException` names: for a type
    /// that is outside the cycle and derives from a type in it, that is where the chain enters the
    /// cycle.
    | Circular of ResolvedTypeIdentity

    /// The chain reaches a shape PawPrint does not implement walking.
    | Unmodelled of UnmodelledBinding

    override this.ToString () : string =
        match this with
        | BaseChainFailure.LoadFailed failure -> string<AssemblyLoadFailure> failure
        | BaseChainFailure.BaseTypeAbsent absent -> string<AbsentBaseType> absent
        | BaseChainFailure.Circular definition -> TypeLoadRefusal.describe (TypeLoadRefusal.CircularBaseType definition)
        | BaseChainFailure.Unmodelled unmodelled -> unmodelled.Diagnostic

type IAssemblyLoad =
    /// <param name="loadedAssemblies">
    /// The assemblies loaded so far. On success the result carries this context again, extended
    /// with whatever the binding had to load; carry that one forward in place of this.
    /// </param>
    /// <param name="referencedIn">
    /// The <em>definition</em> identity of the assembly whose AssemblyReference table
    /// <c>handle</c> indexes. AssemblyReferenceHandles are only meaningful relative to the
    /// assembly that declares them.
    /// </param>
    /// <param name="handle">
    /// The AssemblyReference to bind: a row of <paramref name="referencedIn"/>'s AssemblyReference
    /// table.
    /// </param>
    abstract TryLoadAssembly :
        loadedAssemblies : LoadedAssemblies ->
        referencedIn : AssemblyName ->
        handle : AssemblyReferenceHandle ->
            Result<LoadedAssemblies * DumpedAssembly, AssemblyLoadFailure>

[<RequireQualifiedAccess>]
module IAssemblyLoad =

    /// <summary>
    /// An <c>IAssemblyLoad</c> which refuses to go to disk: it binds an AssemblyReference only if
    /// the load context already holds the assembly. Use it where everything that could possibly
    /// be needed has provably been loaded already, so that a miss is a bug rather than a cue to
    /// read a file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The proof must be evident *at the call site* — typically because every type reachable from
    /// the inputs lives in an assembly you are holding, as in <c>Corelib.concretizeAll</c>, which
    /// touches only corelib types. Do not use it to encode "some earlier sweep primed this": that
    /// is a claim about the whole interpreter, it cannot be checked here, and it is exactly the
    /// claim that rotted in issue #868, where <c>CliType.zeroOf</c> asserted it and a struct's
    /// field type turned out to live in an assembly the guest never named.
    /// </para>
    /// <para>
    /// The uses that do rest on something upstream are those which lay a type out and return a bare
    /// value, with nowhere to put an updated load context or concrete-type registry
    /// (<c>MethodState.Empty</c>, <c>IlMachineManagedByref.zeroOfHandleWithoutLoading</c>). What they
    /// rest on is <c>TypeLayout.prepare</c>, which is the same walk with a loader that may load, so
    /// the two cannot disagree about what a layout needs. They keep this loader on purpose: failing
    /// loudly beats silently re-reading an assembly and discarding the handles minted from it.
    /// </para>
    /// </remarks>
    let alreadyLoadedOnly : IAssemblyLoad =
        { new IAssemblyLoad with
            member _.TryLoadAssembly loaded referencedIn handle =
                let targetRef = loaded.[referencedIn].AssemblyReferences.[handle]

                match loaded.TryResolveReference targetRef with
                | Some target -> Ok (loaded, target)
                | None -> AssemblyLoadFailure.LoadingNotPermitted targetRef |> Error
        }
