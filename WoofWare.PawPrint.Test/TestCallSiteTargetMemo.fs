namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint

/// `RuntimeGlobals._CallSiteTargets` claims that a `call` site which finds its binding there would
/// have bound to the same method afresh. Nothing downstream can tell a wrong entry from a right
/// one, so `RuntimeSetup.CheckCallSiteTargetHits` binds afresh at every hit and compares. These
/// tests check that the memo is filled and consulted, that the check holds over a guest reaching
/// every shape of key, and that the check would catch a wrong entry.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCallSiteTargetMemo =

    /// Call sites in a generic type, in generic methods, behind a `constrained.` prefix resolving a
    /// static abstract method to a struct's and to a class's implementation, and plain ones, each
    /// executed five times, so that every site after its first execution is a hit. The target of
    /// `Ops<T>.BuildTwice`'s calls differs between `Ops<A>` and `Ops<B>` only by the caller's type
    /// generics, and that of `Wrap<T>`'s only by its method generics, so a key that dropped either
    /// would serve one instantiation the other's target. `Seven` and `Eight` have the same
    /// signature, so the corruption tests can redirect one's site to the other.
    let private source =
        """
interface IMaker<TSelf> where TSelf : IMaker<TSelf>
{
    static abstract TSelf Make(int x);
    int Value { get; }
}

struct A : IMaker<A>
{
    public int V;
    public static A Make(int x) => new A { V = x };
    public int Value => V;
}

class B : IMaker<B>
{
    public int V;
    public static B Make(int x) => new B { V = 2 * x };
    public int Value => V;
}

static class Ops<T> where T : IMaker<T>
{
    public static int Build(int x) => T.Make(x).Value;
    public static int BuildTwice(int x) => Build(x) + Build(x);
}

static class Program
{
    static int Twice(int x) => 2 * x;
    static int Seven() => 7;
    static int Eight() => 8;
    static T Id<T>(T x) => x;
    static int Wrap<T>(int x) where T : IMaker<T> => Ops<T>.Build(x);

    static int Main()
    {
        int total = 0;
        for (int i = 0; i < 5; i++)
        {
            total += Twice(i);
            total += Ops<A>.BuildTwice(i);
            total += Ops<B>.BuildTwice(i);
            total += Id<int>(1);
            total += Id<string>("x").Length;
            total += Wrap<A>(1) + Wrap<B>(1);
            total += Seven();
            total += Eight();
        }
        return total;
    }
}
"""

    /// What `Main` returns: 20 + 20 + 40 + 5 + 5 + 15 + 35 + 40.
    let private expectedTotal = 180

    let private image = lazy (Roslyn.compile [ source ])

    /// The guest, started up and about to run `Main`, with `CheckCallSiteTargetHits` set as given.
    let private prepare (checkHits : bool) : Program.PreparedProgram * (unit -> LogLine list) * ILoggerFactory =
        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "CallSiteTargetMemo.cs" ]

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        use peImage = new MemoryStream (image.Force ())

        let (Program.ProgramStartResult.Ready prepared) =
            Program.prepare loggerFactory (Some "CallSiteTargetMemo.cs") peImage (HostConfig.Default dotnetRuntimes)

        let state = prepared.State

        let prepared =
            prepared.WithState
                { state with
                    Setup =
                        { state.Setup with
                            CheckCallSiteTargetHits = checkHits
                        }
                }

        prepared, messages, loggerFactory

    let private exitCodeOf (runEnd : RunEnd) : int =
        match runEnd with
        | RunEnd.Ended (RunOutcome.NormalExit (state, _, _))
        | RunEnd.Ended (RunOutcome.ProcessExit (state, _, _)) -> state.LatchedExitCode
        | other -> failwith $"guest did not exit normally: %O{other}"

    let private finalState (runEnd : RunEnd) : IlMachineState =
        match runEnd with
        | RunEnd.Ended (RunOutcome.NormalExit (state, _, _))
        | RunEnd.Ended (RunOutcome.ProcessExit (state, _, _)) -> state
        | other -> failwith $"guest did not exit normally: %O{other}"

    let private targetNamed
        (name : string)
        (state : IlMachineState)
        : (CallSiteKey * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>) option
        =
        state._CallSiteTargets
        |> Map.toSeq
        |> Seq.tryFind (fun (_, target) -> target.Name = name)

    /// Run `prepared` until both `Seven`'s and `Eight`'s call sites are memoised, which is after the
    /// loop's first pass; point `Seven`'s site at `Eight`; and run to the end.
    let private runWithSevenRedirected (loggerFactory : ILoggerFactory) (prepared : Program.PreparedProgram) : RunEnd =
        let logger = loggerFactory.CreateLogger "TestCallSiteTargetMemo"

        let rec untilBothMemoised (prepared : Program.PreparedProgram) : Program.PreparedProgram =
            match targetNamed "Seven" prepared.State, targetNamed "Eight" prepared.State with
            | Some (sevenSite, _), Some (_, eight) ->
                prepared.WithState (prepared.State.WithCallSiteTarget sevenSite eight)
            | _ ->

            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.InstructionStepped (prepared, _, _, _)
            | Program.ProgramStepOutcome.WorkerTerminated (prepared, _) -> untilBothMemoised prepared
            | Program.ProgramStepOutcome.Completed outcome ->
                failwith $"the guest ended (%O{outcome}) before Seven's and Eight's call sites were both memoised"
            | Program.ProgramStepOutcome.Deadlocked (_, stuck) -> failwith $"the guest deadlocked: %s{stuck}"

        Program.pumpPrepared loggerFactory logger (untilBothMemoised prepared)

    let private withMessagesOnFailure (messages : unit -> LogLine list) (f : unit -> 'a) : 'a =
        try
            f ()
        with _ ->
            for message in messages () do
                System.Console.Error.WriteLine $"{message}"

            reraise ()

    /// `Caller.CallDef<D>`'s `constrained.` call, where `D` is a type Reflection.Emit defines. A
    /// dynamic module's metadata grows as more is defined into it, so binding that call again later
    /// can see rows the first binding did not; the memo must not record it.
    let private dynamicSource =
        """
using System;
using System.Reflection;
using System.Reflection.Emit;

public interface IDef { static virtual int M() => 3; }

public static class Caller
{
    public static int CallDef<T>() where T : IDef => T.M();
    public static int Plain() => 4;
}

public static class Program
{
    public static int Main()
    {
        ModuleBuilder module =
            AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CallSiteMemoDynamic"), AssemblyBuilderAccess.Run)
                .DefineDynamicModule("CallSiteMemoDynamic");
        TypeBuilder builder = module.DefineType("D", TypeAttributes.Public);
        builder.AddInterfaceImplementation(typeof(IDef));
        Type d = builder.CreateType();
        MethodInfo callDef = typeof(Caller).GetMethod("CallDef").MakeGenericMethod(d);
        int total = 0;
        for (int i = 0; i < 3; i++)
        {
            total += (int)callDef.Invoke(null, null);
            total += Caller.Plain();
        }
        return total;
    }
}
"""

    /// Whether `handle` is, or is built from, a type of a dynamic assembly.
    let rec private namesDynamicType (state : IlMachineState) (handle : ConcreteTypeHandle) : bool =
        match handle with
        | ConcreteTypeHandle.Concrete _ ->
            match AllConcreteTypes.lookup handle state.TypeSystem.ConcreteTypes with
            | None -> failwith $"concrete handle %O{handle} is not registered"
            | Some ty ->
                state.TypeSystem._LoadedAssemblies.IsDynamic ty.AssemblyFullName
                || ty.Generics |> Seq.exists (namesDynamicType state)
        | ConcreteTypeHandle.Byref element
        | ConcreteTypeHandle.Pointer element
        | ConcreteTypeHandle.OneDimArrayZero element
        | ConcreteTypeHandle.Array (element, _) -> namesDynamicType state element
        | ConcreteTypeHandle.FunctionPointer _
        | ConcreteTypeHandle.Continuation _ -> false

    [<Test>]
    let ``No call site whose binding reads a dynamic module's metadata is memoised`` () =
        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "CallSiteMemoDynamic.cs" ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let hostConfig = HostConfig.Default dotnetRuntimes

        let hostConfig =
            { hostConfig with
                Guest =
                    { hostConfig.Guest with
                        AppContext =
                            AppContextProperties.ofMap (
                                Map.ofList
                                    [
                                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    ]
                            )
                    }
            }

        use peImage = new MemoryStream (Roslyn.compile [ dynamicSource ])

        withMessagesOnFailure
            messages
            (fun () ->
                let (Program.ProgramStartResult.Ready prepared) =
                    Program.prepare loggerFactory (Some "CallSiteMemoDynamic.cs") peImage hostConfig

                let state = prepared.State

                let prepared =
                    prepared.WithState
                        { state with
                            Setup =
                                { state.Setup with
                                    CheckCallSiteTargetHits = true
                                }
                        }

                let runEnd =
                    Program.pumpPrepared loggerFactory (loggerFactory.CreateLogger "TestCallSiteTargetMemo") prepared

                exitCodeOf runEnd |> shouldEqual 21

                let state = finalState runEnd
                let entries = state._CallSiteTargets |> Map.toList

                let namesDynamic (key : CallSiteKey) : bool =
                    match key.Method with
                    | StackShapeKey.Metadata (assembly, _, _, typeGenerics, methodGenerics) ->
                        state.TypeSystem._LoadedAssemblies.IsDynamic assembly
                        || typeGenerics |> List.exists (namesDynamicType state)
                        || methodGenerics |> List.exists (namesDynamicType state)
                        || key.Constrained |> Option.exists (namesDynamicType state)
                    | StackShapeKey.Dynamic _ -> true

                // The run must have memoised something, `Plain`'s site among it, or finding nothing
                // dynamic below would show nothing.
                entries
                |> List.exists (fun (_, target) -> target.Name = "Plain")
                |> shouldEqual true

                entries
                |> List.filter (fun (key, _) -> namesDynamic key)
                |> List.map (fun (key, target) -> $"%O{key} -> %O{target}")
                |> shouldEqual []
            )

    [<Test>]
    let ``Every call site target hit agrees with binding the call afresh`` () =
        let prepared, messages, loggerFactory = prepare true
        use _loggerFactoryResource = loggerFactory

        withMessagesOnFailure
            messages
            (fun () ->
                let runEnd =
                    Program.pumpPrepared loggerFactory (loggerFactory.CreateLogger "TestCallSiteTargetMemo") prepared

                exitCodeOf runEnd |> shouldEqual expectedTotal

                let entries = (finalState runEnd)._CallSiteTargets |> Map.toList

                let state = finalState runEnd

                let rec describeConcrete (ty : ConcreteType<ConcreteTypeHandle>) : string =
                    if ty.Generics.IsEmpty then
                        ty.Name
                    else
                        $"""%s{ty.Name}<%s{ty.Generics |> Seq.map describeType |> String.concat ","}>"""

                and describeType (handle : ConcreteTypeHandle) : string =
                    match handle with
                    | ConcreteTypeHandle.Concrete _ ->
                        match AllConcreteTypes.lookup handle state.TypeSystem.ConcreteTypes with
                        | None -> failwith $"concrete handle %O{handle} is not registered"
                        | Some ty -> describeConcrete ty
                    | other -> $"%O{other}"

                let describeTypes (handles : ConcreteTypeHandle seq) : string =
                    handles |> Seq.map describeType |> String.concat ","

                let guestAssembly =
                    entries
                    |> List.pick (fun (key, target) ->
                        match key.Method with
                        | StackShapeKey.Metadata (assembly, _, _, _, _) when target.Name = "Seven" -> Some assembly
                        | _ -> None
                    )

                // Each of the guest's sites, as caller instantiation, prefix and target. CoreLib's
                // startup memoises sites of every shape too, so only the guest's say anything.
                let guestBindings =
                    entries
                    |> List.choose (fun (key, target) ->
                        match key.Method with
                        | StackShapeKey.Metadata (assembly, _, _, typeGenerics, methodGenerics) when
                            assembly = guestAssembly
                            ->
                            let constrained =
                                key.Constrained |> Option.map describeType |> Option.defaultValue "-"

                            let targetType = describeConcrete target.RequiredDeclaringType

                            Some
                                $"[%s{describeTypes typeGenerics}][%s{describeTypes methodGenerics}] %s{constrained} -> %s{targetType}.%s{target.Name}<%s{describeTypes target.Generics}>"
                        | _ -> None
                    )
                    |> Set.ofList

                let expected =
                    [
                        // `Ops<T>.BuildTwice`: two sites per instantiation, told apart only by the
                        // caller's type generics.
                        "[A][] - -> Ops`1<A>.Build<>"
                        "[B][] - -> Ops`1<B>.Build<>"
                        // `Ops<T>.Build`'s `constrained.` call.
                        "[A][] A -> A.Make<>"
                        "[B][] B -> B.Make<>"
                        // `Wrap<T>`: told apart only by the caller's method generics.
                        "[][A] - -> Ops`1<A>.Build<>"
                        "[][B] - -> Ops`1<B>.Build<>"
                        "[][] - -> Program.Seven<>"
                        "[][] - -> Program.Eight<>"
                    ]
                    |> Set.ofList

                Set.difference expected guestBindings |> shouldEqual Set.empty
            )

    [<Test>]
    let ``Checking hits catches a call site target that disagrees with binding afresh`` () =
        let prepared, messages, loggerFactory = prepare true
        use _loggerFactoryResource = loggerFactory

        let error =
            try
                runWithSevenRedirected loggerFactory prepared |> ignore
                None
            with e ->
                Some (e.ToString ())

        match error with
        | None ->
            for message in messages () do
                System.Console.Error.WriteLine $"{message}"

            failwith "the run ended normally, though Seven's call site was memoised as binding to Eight"
        | Some error -> error |> shouldContainText "_CallSiteTargets"

    [<Test>]
    let ``A call site target hit is what the call executes`` () =
        let prepared, messages, loggerFactory = prepare false
        use _loggerFactoryResource = loggerFactory

        withMessagesOnFailure
            messages
            (fun () ->
                // Seven's site runs Seven on the loop's first pass and Eight on the other four.
                runWithSevenRedirected loggerFactory prepared
                |> exitCodeOf
                |> shouldEqual (expectedTotal - 4 * 7 + 4 * 8)
            )
