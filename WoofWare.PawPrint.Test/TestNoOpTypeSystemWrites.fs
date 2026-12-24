namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open Microsoft.FSharp.Reflection
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// An operation on the type system that learns nothing new hands back the type system it was
/// given, so that the state above it need not be copied either.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNoOpTypeSystemWrites =

    /// Concretising a type that is already concretised returns the very state it was given: for
    /// every CoreLib type, and each generic one over `int`.
    [<Test>]
    let ``concretising a type a second time returns the same state`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let corelib = Assembly.readFile loggerFactory HostImage.coreLibPath
        let hostCoreLib = typeof<obj>.Assembly
        let bct = BaseClassTypes.ofCorelib corelib

        let loaded =
            LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

        let mutable state =
            (TypeSystemState.Empty HostImage.nativeRuntime).WithContext
                loaded
                (Corelib.concretizeAll loaded bct AllConcreteTypes.Empty)

        let mutable checkedTypes = 0
        let failures = ResizeArray<string> ()

        let concretize (state : TypeSystemState) (spelled : TypeDefn) =
            TypeSystemState.concretizeType
                loggerFactory
                HostImage.assemblies
                bct
                state
                corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                spelled

        let check (name : string) (spelled : TypeDefn) : unit =
            let first, handle = concretize state spelled

            match handle with
            | Error _ -> ()
            | Ok _ ->
                let second, _ = concretize first spelled
                checkedTypes <- checkedTypes + 1

                if not (Object.ReferenceEquals (first, second)) then
                    failures.Add name

                state <- first

        // The first row is `<Module>`, which reflection does not resolve as a type.
        for KeyValue (handle, ty) in corelib.TypeDefs do
            if MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit handle : EntityHandle) > 1 then
                let host =
                    hostCoreLib.ManifestModule.ResolveType (
                        MetadataTokens.GetToken (TypeDefinitionHandle.op_Implicit handle : EntityHandle)
                    )

                let kind =
                    if host.IsValueType then
                        SignatureTypeKind.ValueType
                    else
                        SignatureTypeKind.Class

                let definition = TypeDefn.FromDefinition (ty.Identity, kind)

                if not host.IsGenericTypeDefinition then
                    check host.FullName definition
                else
                    let arity = host.GetGenericArguments().Length

                    TypeDefn.GenericInstantiation (
                        definition,
                        ImmutableArray.CreateRange (List.replicate arity (TypeDefn.PrimitiveType PrimitiveType.Int32))
                    )
                    |> check $"%s{host.FullName}<int...>"

        checkedTypes |> shouldBeGreaterThan 2000

        if failures.Count > 0 then
            let sample = failures |> Seq.truncate 10 |> String.concat ", "

            failwith
                $"%d{failures.Count} of %d{checkedTypes} types rebuilt the type system on a second concretisation, among them: %s{sample}"

    /// Handing the machine back the type system it already holds hands back the machine itself.
    [<Test>]
    let ``replacing the type system by itself returns the same machine state`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let corelib = Assembly.readFile loggerFactory HostImage.coreLibPath

        let state =
            IlMachineState.initial loggerFactory HostImage.assemblies HostImage.nativeRuntime corelib

        Object.ReferenceEquals (state.WithTypeSystem state.TypeSystem, state)
        |> shouldEqual true

        // A different type system is a different machine state.
        let other = state.WithTypeSystem (TypeSystemState.Empty HostImage.nativeRuntime)
        Object.ReferenceEquals (other, state) |> shouldEqual false

/// No step of a guest rebuilds the type system, or the assemblies it has loaded, without
/// changing one of their fields: a step that learns nothing about types shares the type system
/// with the state before it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs a guest under the interpreter; see AGENTS.md.
[<Category("Guest")>]
[<Explicit>]
module TestNoOpTypeSystemWritesGuest =

    let private dotnetRuntimes : TrustedPlatformAssemblies =
        FrameworkUnderTest.assembliesFor
            (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
            GuestApplication.InMemory

    /// Fields, statics, generics, arrays, boxing and type tests: the instructions whose type
    /// lookups are answered from what the type system already holds once the program is warm.
    let private source : string =
        """
using System;
using System.Collections.Generic;

class Box<T> { public T Value; public Box(T v) { Value = v; } }
struct Pair { public int A; public long B; }

static class Program
{
    static int counter;

    static int Main()
    {
        var list = new List<int>();
        for (int i = 0; i < 50; i++) { list.Add(i); counter += i; }
        var box = new Box<string>("x");
        for (int i = 0; i < 20; i++) { box.Value = box.Value + "y"; }
        var pair = new Pair { A = 1, B = 2 };
        object boxed = pair;
        var unboxed = (Pair)boxed;
        int[] array = new int[4];
        for (int i = 0; i < array.Length; i++) { array[i] = unboxed.A + i; }
        if (boxed is Pair) { counter++; }
        return (counter + array[3] + box.Value.Length + list.Count) % 100;
    }
}
"""

    /// The fields of `value`, a record, public or not.
    let private fieldsOf (value : obj) : obj[] =
        let flags = BindingFlags.Public ||| BindingFlags.NonPublic

        FSharpType.GetRecordFields (value.GetType (), flags)
        |> Array.map (fun field -> field.GetValue value)

    let private sameField (a : obj) (b : obj) : bool =
        if isNull a then isNull b
        elif a.GetType().IsValueType then a.Equals b
        else Object.ReferenceEquals (a, b)

    /// Whether `after` is a different record from `before` with every field the same.
    let private rebuiltUnchanged (before : obj) (after : obj) : bool =
        not (Object.ReferenceEquals (before, after))
        && Array.forall2 sameField (fieldsOf before) (fieldsOf after)

    [<Test>]
    let ``no step rebuilds the type system without changing it`` () : unit =
        let loggerFactory, logger =
            let _, lf = LoggerFactory.makeTest ()
            lf, lf.CreateLogger "TestNoOpTypeSystemWrites"

        let image = Roslyn.compile [ source ]
        use peImage = new MemoryStream (image)

        let (Program.ProgramStartResult.Ready prepared) =
            Program.prepare loggerFactory (Some "NoOpTypeSystemWrites.cs") peImage (HostConfig.Default dotnetRuntimes)

        let mutable steps = 0
        let mutable changed = 0
        let mutable typeSystemRebuilds = 0
        let mutable loadedAssembliesRebuilds = 0

        let observe (before : IlMachineState) (after : IlMachineState) : unit =
            steps <- steps + 1

            if not (Object.ReferenceEquals (before.TypeSystem, after.TypeSystem)) then
                changed <- changed + 1

            if rebuiltUnchanged before.TypeSystem after.TypeSystem then
                typeSystemRebuilds <- typeSystemRebuilds + 1

            if rebuiltUnchanged before.TypeSystem._LoadedAssemblies after.TypeSystem._LoadedAssemblies then
                loadedAssembliesRebuilds <- loadedAssembliesRebuilds + 1

        // The guest takes about 6,500 steps; a guest that stays runnable without finishing must
        // fail here rather than hold the run until its timeout.
        let stepBudget = 200_000

        let rec go (prepared : Program.PreparedProgram) : RunOutcome =
            if steps > stepBudget then
                failwith $"the guest did not finish within %d{stepBudget} steps"

            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.Completed outcome -> outcome
            | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                failwith $"the guest deadlocked: %s{GuestLocation.renderThreads stuck}"
            | Program.ProgramStepOutcome.InstructionStepped (next, _, _, _)
            | Program.ProgramStepOutcome.WorkerTerminated (next, _) ->
                observe prepared.State next.State
                go next

        match go prepared with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 1
        | other -> failwith $"expected the guest to exit normally: %A{other}"

        // The run is long enough to say something, and the type system did change in it.
        steps |> shouldBeGreaterThan 5000
        changed |> shouldBeGreaterThan 0

        (typeSystemRebuilds, loadedAssembliesRebuilds) |> shouldEqual (0, 0)
