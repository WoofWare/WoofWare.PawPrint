namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// Which handler `NativeDispatch` runs a native method with: the one its keyed table binds the
/// method's `NativeIdentity` to, else the first of the fallback handlers that implements it. The
/// natives are a guest's own, so that each has the identity the test needs on every runtime, and
/// the handlers are the test's, which record that they ran.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeDispatch =

    let private source : string =
        """
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static class Entry
{
    [DllImport("libguest")]
    public static extern int Imported();

    [MethodImpl(MethodImplOptions.InternalCall)]
    public static extern int Internal();

    public static int Main(string[] args)
    {
        return 0;
    }
}
"""

    let private prepareProgram (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory) : Program.PreparedProgram =
        let image =
            Roslyn.compileAssemblyWithResources "NativeDispatchTest" OutputKind.ConsoleApplication [] [] [ source ]

        use peImage = new MemoryStream (image)

        match
            Program.prepare
                loggerFactory
                (Some "NativeDispatchTest.cs")
                peImage
                (HostConfig.Default (
                    FrameworkUnderTest.assembliesFor
                        (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                        GuestApplication.InMemory
                ))
        with
        | Program.ProgramStartResult.Ready prepared -> prepared

    /// A native call, on the entry thread, of the guest's method `name`.
    let private nativeCall
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (prepared : Program.PreparedProgram)
        (name : string)
        : NativeCallContext
        =
        let bct = prepared.BaseClassTypes
        let state = prepared.State
        let frame = state.ThreadState.[prepared.EntryThread].MethodState

        // Not the entry frame's assembly: on .NET 11 that frame is CoreLib's `Environment.CallEntryPoint`.
        let guest = state.LoadedAssembly state.EntryAssembly.FullName |> Option.get

        let entry =
            guest.TryGetTopLevelTypeDef "" "Entry"
            |> Option.defaultWith (fun () -> failwith "the guest declares no type Entry")

        let raw =
            match entry.Methods |> List.filter (fun m -> m.Name = name) with
            | [ method ] -> method
            | methods -> failwith $"expected one method %s{name} on Entry, found %d{methods.Length}"

        let state, methodResult =
            ExecutionConcretization.concretizeMethodWithTypeGenerics
                loggerFactory
                bct
                ImmutableArray.Empty
                raw
                None
                guest.DefinitionFullName
                ImmutableArray.Empty
                state

        let method, _ = BindingResult.value methodResult

        {
            LoggerFactory = loggerFactory
            BaseClassTypes = bct
            Thread = prepared.EntryThread
            State = state
            Instruction =
                { frame with
                    ExecutingMethod = method
                    Arguments = ImmutableArray.Empty
                    EvaluationStack = EvalStack.Empty
                }
            TargetAssembly = guest
            TargetType = entry
        }

    /// Which of the test's handlers ran, in order.
    type private Ran =
        | Keyed of NativeIdentity
        | Fallback of int

    /// Dispatches `ctx` with `keyed` binding each of its identities to a handler that records it,
    /// and with fallback handlers that record their index, of which those in `implementing`
    /// implement the method. What dispatch returned, and which handlers ran.
    let private dispatch
        (keyed : NativeIdentity list)
        (fallbackCount : int)
        (implementing : Set<int>)
        (ctx : NativeCallContext)
        : bool * Ran list
        =
        let ran = ResizeArray<Ran> ()

        let table =
            keyed
            |> List.map (fun identity ->
                identity,
                (fun (ctx : NativeCallContext) ->
                    ran.Add (Ran.Keyed identity)
                    NativeHandlerResult.Completed (ctx.State, StepEffect.NoEffect)
                )
            )
            |> NativeDispatch.keyedTable

        let fallback =
            List.init
                fallbackCount
                (fun index (ctx : NativeCallContext) ->
                    ran.Add (Ran.Fallback index)

                    if implementing.Contains index then
                        Some (NativeHandlerResult.Completed (ctx.State, StepEffect.NoEffect))
                    else
                        None
                )

        let result = NativeDispatch.tryExecuteWith table fallback ctx
        result.IsSome, List.ofSeq ran

    let private imported : NativeIdentity =
        NativeIdentity.PInvoke ("libguest", "Imported")

    [<Test>]
    let ``a method whose identity is keyed runs that handler, and no fallback`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        let prepared = prepareProgram loggerFactory
        let ctx = nativeCall loggerFactory prepared "Imported"

        dispatch [ NativeIdentity.PInvoke ("libguest", "Other") ; imported ] 2 (Set.ofList [ 0 ; 1 ]) ctx
        |> shouldEqual (true, [ Ran.Keyed imported ])

    [<Test>]
    let ``a method whose identity is not keyed runs the fallbacks in order until one implements it`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        let prepared = prepareProgram loggerFactory
        let ctx = nativeCall loggerFactory prepared "Imported"

        // Keyed by the wrong library, and by the wrong entry point.
        let keyed =
            [
                NativeIdentity.PInvoke ("libother", "Imported")
                NativeIdentity.PInvoke ("libguest", "Other")
                NativeIdentity.StringConstructor
            ]

        dispatch keyed 3 (Set.ofList [ 1 ; 2 ]) ctx
        |> shouldEqual (true, [ Ran.Fallback 0 ; Ran.Fallback 1 ])

        dispatch keyed 3 Set.empty ctx
        |> shouldEqual (false, [ Ran.Fallback 0 ; Ran.Fallback 1 ; Ran.Fallback 2 ])

    [<Test>]
    let ``a method the identity cannot name runs the fallbacks`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        let prepared = prepareProgram loggerFactory
        let ctx = nativeCall loggerFactory prepared "Internal"

        NativeIdentity.ofMethod ctx.TargetAssembly ctx.Instruction.ExecutingMethod.TryMetadata.Value.Handle
        |> shouldEqual (Error UnnamedNative.InternalCallOutsideCoreLib)

        dispatch [ imported ] 2 (Set.ofList [ 1 ]) ctx
        |> shouldEqual (true, [ Ran.Fallback 0 ; Ran.Fallback 1 ])

    [<Test>]
    let ``a keyed table holds each entry, and refuses two entries of one identity`` () : unit =
        // A few names, so that duplicates are common.
        let genName : Gen<string> = Gen.elements [ "a" ; "b" ; "c" ]

        let genIdentity : Gen<NativeIdentity> =
            Gen.oneof
                [
                    Gen.constant NativeIdentity.StringConstructor
                    Gen.zip genName genName |> Gen.map NativeIdentity.PInvoke
                    Gen.zip genName genName
                    |> Gen.map (TabulatedNative.FCall >> NativeIdentity.CoreLib)
                    Gen.zip genName genName
                    |> Gen.map (TabulatedNative.InstanceFCall >> NativeIdentity.CoreLib)
                    genName |> Gen.map (TabulatedNative.QCall >> NativeIdentity.CoreLib)
                ]

        let property (identities : NativeIdentity list) : unit =
            let entries = identities |> List.mapi (fun index identity -> identity, index)

            let built =
                try
                    Ok (NativeDispatch.keyedTable entries)
                with e ->
                    Error e.Message

            match built with
            | Ok table ->
                List.distinct identities |> shouldEqual identities
                table |> Map.toList |> List.sortBy snd |> shouldEqual entries
            | Error message ->
                let duplicate =
                    identities
                    |> List.countBy id
                    |> List.filter (fun (_, count) -> count > 1)
                    |> List.map fst

                duplicate |> shouldNotEqual []

                duplicate
                |> List.exists (fun identity -> message.Contains $"%A{identity}")
                |> shouldEqual true

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 500,
            Prop.forAll (Arb.fromGen (Gen.listOf genIdentity)) property
        )

    /// A named native that a supported runtime's linux-x64 or osx-arm64 pack declares.
    type private DeclaredNative =
        {
            Runtime : EmulatedRuntime
            Flavour : SimulatedUnixFlavour
            /// The simple name of the assembly declaring it.
            Assembly : string
            Identity : NativeIdentity
            /// Whether the method is marked `[Intrinsic]`.
            IsIntrinsic : bool
            /// `NativeDispatch.unsupportedDeclaration` of a P/Invoke.
            UnsupportedDeclaration : string list
        }

    /// Every named native that some supported runtime's linux-x64 or osx-arm64 pack declares, once per
    /// assembly of each pack declaring it.
    let private declaredNatives : Lazy<Set<DeclaredNative>> =
        lazy
            let _, loggerFactory = LoggerFactory.makeTest ()

            [
                for runtime in EmulatedRuntime.supported do
                    for flavour in [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ] do
                        let directory = FrameworkUnderTest.requireFrameworkPackDirectoryOf flavour runtime

                        for path in Directory.GetFiles (directory, "*.dll") |> Array.sort do
                            use stream = File.OpenRead path
                            use assembly = Assembly.read loggerFactory (Some path) stream

                            for KeyValue (handle, method) in assembly.Methods do
                                match method.Body with
                                | MethodBody.InternalCall
                                | MethodBody.PInvoke ->
                                    match NativeIdentity.ofMethod assembly handle with
                                    | Ok identity ->
                                        yield
                                            {
                                                Runtime = runtime
                                                Flavour = flavour
                                                Assembly = Path.GetFileNameWithoutExtension path
                                                Identity = identity
                                                IsIntrinsic = IntrinsicBody.isIntrinsic assembly handle
                                                UnsupportedDeclaration =
                                                    if method.TryNativeImport.IsSome then
                                                        NativeDispatch.unsupportedDeclaration assembly handle
                                                    else
                                                        []
                                            }
                                    | Error _ -> ()
                                | MethodBody.Il _
                                | MethodBody.AsyncIl _
                                | MethodBody.Abstract
                                | MethodBody.MissingIl
                                | MethodBody.RuntimeProvided _ -> ()
            ]
            |> Set.ofList

    /// Every `NativeIdentity` that some supported runtime's linux-x64 or osx-arm64 pack declares.
    let private declaredIdentities : Lazy<Set<NativeIdentity>> =
        lazy (declaredNatives.Force () |> Set.map _.Identity)

    [<Test>]
    let ``every intrinsic native of Math and MathF has a keyed handler on each runtime declaring it`` () : unit =
        let mathNatives =
            declaredNatives.Force ()
            |> Set.filter (fun native ->
                match native.Identity with
                | NativeIdentity.CoreLib (TabulatedNative.FCall (declaringType, _)) ->
                    native.IsIntrinsic
                    && (declaringType = "System.Math" || declaringType = "System.MathF")
                | NativeIdentity.CoreLib _
                | NativeIdentity.StringConstructor
                | NativeIdentity.PInvoke _ -> false
            )

        // Without this, a filter that matched nothing would pass.
        mathNatives |> Set.isEmpty |> shouldEqual false

        [
            for native in mathNatives do
                if not ((NativeDispatch.keyedHandlers native.Runtime).ContainsKey native.Identity) then
                    yield native.Runtime, native.Identity
        ]
        |> shouldEqual []

    /// Whether PawPrint implements a declared native. `newobj` runs `String`'s constructors without a
    /// handler; every other native that a supported framework declares has a keyed one if any.
    let private isImplemented (native : DeclaredNative) : bool =
        match native.Identity with
        | NativeIdentity.StringConstructor -> true
        | NativeIdentity.CoreLib _
        | NativeIdentity.PInvoke _ -> (NativeDispatch.keyedHandlers native.Runtime).ContainsKey native.Identity

    /// Prints every native the supported frameworks declare that PawPrint does not implement, one line
    /// each: which packs declare it, its library or kind, its name, and the assemblies declaring it.
    /// A native with a handler that refuses some of its inputs counts as implemented, and one listed
    /// may be unreachable, because PawPrint intercepts its managed caller. To run it:
    ///
    /// `dotnet test --filter "Name~survey" --logger "console;verbosity=detailed"`
    [<Test>]
    [<Explicit "Prints a report, and checks nothing">]
    let ``survey of the natives PawPrint does not implement`` () : unit =
        let describe (identity : NativeIdentity) : string * string =
            match identity with
            | NativeIdentity.CoreLib (TabulatedNative.FCall (declaringType, method))
            | NativeIdentity.CoreLib (TabulatedNative.InstanceFCall (declaringType, method)) ->
                "InternalCall", $"%s{declaringType}::%s{method}"
            | NativeIdentity.CoreLib (TabulatedNative.QCall entryPoint) -> "QCall", entryPoint
            | NativeIdentity.StringConstructor -> "InternalCall", "System.String::.ctor"
            | NativeIdentity.PInvoke (library, entryPoint) -> library, entryPoint

        let pack (native : DeclaredNative) : string =
            $"%O{native.Runtime}-%O{native.Flavour}"

        let declared = declaredNatives.Force ()
        let implemented, unimplemented = declared |> Set.partition isImplemented
        let packs = declared |> Set.map pack

        TestContext.Out.WriteLine "natives declared, by pack and kind: implemented / unimplemented"

        for packName in packs do
            for kind in declared |> Set.map (_.Identity >> describe >> fst) do
                let count (natives : Set<DeclaredNative>) : int =
                    natives
                    |> Seq.filter (fun native -> pack native = packName && fst (describe native.Identity) = kind)
                    |> Seq.distinctBy _.Identity
                    |> Seq.length

                if count implemented + count unimplemented > 0 then
                    TestContext.Out.WriteLine $"%s{packName}\t%s{kind}\t%d{count implemented} / %d{count unimplemented}"

        TestContext.Out.WriteLine "unimplemented: kind, name, packs, declaring assemblies"

        for (kind, name), natives in
            unimplemented
            |> List.ofSeq
            |> List.groupBy (_.Identity >> describe)
            |> List.sortBy fst do
            let declaringPacks =
                let these = natives |> List.map pack |> Set.ofList

                if these = packs then
                    "every pack"
                else
                    String.concat "," these

            let assemblies = natives |> List.map _.Assembly |> Set.ofList |> String.concat ","
            TestContext.Out.WriteLine $"%s{kind}\t%s{name}\t%s{declaringPacks}\t%s{assemblies}"

    [<Test>]
    let ``every keyed handler's identity is a native some supported framework declares`` () : unit =
        let declared = declaredIdentities.Force ()

        // A key only one runtime declares may be in both runtimes' tables, since the other never
        // looks it up; a key no runtime declares is a handler nothing can reach.
        [
            for runtime in EmulatedRuntime.supported do
                for KeyValue (identity, _) in NativeDispatch.keyedHandlers runtime do
                    if not (declared.Contains identity) then
                        yield runtime, identity
        ]
        |> shouldEqual []

    /// Declarations of one native, which answers the process id whatever it is passed: one for each way a
    /// declaration can have CoreCLR do more than pass each argument and the result as its type says, or refuse
    /// the call, and some that have it do neither. `attributes` is of the assembly.
    ///
    /// The program calls each, and exits with 0 if those that answer the process id are exactly those its
    /// arguments name.
    let private declarations (attributes : string) : string =
        $$"""
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

{{attributes}}

public static unsafe class Declarations
{
    private const string Lib = "libSystem.Native";
    private const string Pid = "SystemNative_GetPid";

    [DllImport(Lib, EntryPoint = Pid)] static extern int Plain(int x, byte* p);
    [DllImport(Lib, EntryPoint = Pid), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })] static extern int Swift();
    [DllImport(Lib, EntryPoint = Pid, CallingConvention = CallingConvention.Cdecl)] static extern int Cdecl();
    [DllImport(Lib, EntryPoint = Pid, CallingConvention = CallingConvention.StdCall)] static extern int Stdcall();
    [DllImport(Lib, EntryPoint = Pid, CallingConvention = CallingConvention.ThisCall)] static extern int Thiscall(int x);
    [DllImport(Lib, EntryPoint = Pid), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvMemberFunction) })] static extern int MemberFunction(int x);
    [DllImport(Lib, EntryPoint = Pid, SetLastError = true)] static extern int SetsLastError();
    [DllImport(Lib, EntryPoint = Pid)] [return: MarshalAs(UnmanagedType.I4)] static extern int MarshalsReturnAsItself();
    [DllImport(Lib, EntryPoint = Pid)] [return: MarshalAs(UnmanagedType.LPStr)] static extern int MarshalsReturn();
    [DllImport(Lib, EntryPoint = Pid)] static extern int MarshalsParameter(int x, [MarshalAs(UnmanagedType.LPStr)] int y);

    [DllImport(Lib, EntryPoint = Pid, PreserveSig = false)] static extern int NoPreserveSig();
    [DllImport(Lib, EntryPoint = Pid), LCIDConversion(0)] static extern int PassesLocale(int x);
    [DllImport(Lib, EntryPoint = Pid)] static extern int TakesVariableArguments(__arglist);
    [DllImport(Lib, EntryPoint = Pid), MethodImpl(MethodImplOptions.Synchronized)] static extern int Synchronized();
    [DllImport(Lib, EntryPoint = Pid, CallingConvention = CallingConvention.ThisCall)] static extern int ThiscallWithoutArguments();
    [DllImport(Lib, EntryPoint = Pid, CallingConvention = CallingConvention.FastCall)] static extern int Fastcall(int x);
    [DllImport(Lib, EntryPoint = Pid), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl), typeof(CallConvStdcall) })] static extern int TwoConventions();
    [DllImport(Lib, EntryPoint = Pid), UnmanagedCallersOnly] static extern int CallersOnly();

    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesByref(ref int x);
    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesString(string x);
    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesArray(int[] x);
    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesClass(Action x);
    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesValues(DayOfWeek x, Pair y, bool z, char c, double d, nint n);
    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesPointers(int** x, delegate* unmanaged<ref int, void> y);

    [DllImport(Lib, EntryPoint = Pid)] static extern int PassesOut(out int x, [In, Out] ref int y, [In] int z);
    [DllImport(Lib, EntryPoint = Pid, CharSet = CharSet.Unicode)] static extern int PassesOutString([Out] string x);

    public struct Pair { public int X; public int Y; }

    static readonly Dictionary<string, Func<int>> Calls = new()
    {
        ["Plain"] = () => Plain(1, null),
        ["Swift"] = () => Swift(),
        ["Cdecl"] = () => Cdecl(),
        ["Stdcall"] = () => Stdcall(),
        ["Thiscall"] = () => Thiscall(1),
        ["MemberFunction"] = () => MemberFunction(1),
        ["SetsLastError"] = () => SetsLastError(),
        ["MarshalsReturnAsItself"] = () => MarshalsReturnAsItself(),
        ["MarshalsReturn"] = () => MarshalsReturn(),
        ["MarshalsParameter"] = () => MarshalsParameter(1, 2),
        ["NoPreserveSig"] = () => NoPreserveSig(),
        ["PassesLocale"] = () => PassesLocale(1),
        ["TakesVariableArguments"] = () => TakesVariableArguments(__arglist(1)),
        ["Synchronized"] = () => Synchronized(),
        ["ThiscallWithoutArguments"] = () => ThiscallWithoutArguments(),
        ["Fastcall"] = () => Fastcall(1),
        ["TwoConventions"] = () => TwoConventions(),
        ["PassesByref"] = () => { int x = 1; return PassesByref(ref x); },
        ["PassesOut"] = () => { int y = 1; return PassesOut(out int x, ref y, 1); },
        ["PassesOutString"] = () => PassesOutString("x"),
        ["PassesString"] = () => PassesString("x"),
        ["PassesArray"] = () => PassesArray(new int[1]),
        ["PassesClass"] = () => PassesClass(() => { }),
        ["PassesValues"] = () => PassesValues(DayOfWeek.Friday, default, true, 'c', 1.0, 1),
        ["PassesPointers"] = () => PassesPointers(null, null),
        ["CallersOnly"] = () => ((delegate* unmanaged<int>)&CallersOnly)(),
    };

    public static int Main(string[] args)
    {
        var answering = new HashSet<string>();
        foreach (var (name, call) in Calls)
        {
            try
            {
                if (call() == Environment.ProcessId) answering.Add(name);
            }
            catch (Exception e) when (e is TypeLoadException or InvalidProgramException or MarshalDirectiveException or NotSupportedException)
            {
            }
        }

        return answering.SetEquals(args) ? 0 : 1;
    }
}
"""

    /// As `declarations`, those that C# cannot make: each is the `GetPid` of the type of its name.
    let private fabricatedDeclarations () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "FabricatedDeclarations", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "FabricatedDeclarations"

        let newClass (name : string) : TypeBuilder =
            let declaring = modul.DefineType (name, TypeAttributes.Public)

            declaring.DefineDefaultConstructor MethodAttributes.Public
            |> ignore<ConstructorBuilder>

            declaring

        // CoreCLR gives a P/Invoke of this type the convention that its attribute says.
        let newDelegate (name : string) : TypeBuilder =
            let declaring =
                modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed, typeof<MulticastDelegate>)

            CustomAttributeBuilder (
                typeof<UnmanagedFunctionPointerAttribute>.GetConstructor [| typeof<CallingConvention> |],
                [| box CallingConvention.ThisCall |]
            )
            |> declaring.SetCustomAttribute

            declaring
                .DefineConstructor(
                    MethodAttributes.Public,
                    CallingConventions.Standard,
                    [| typeof<obj> ; typeof<nativeint> |]
                )
                .SetImplementationFlags
                MethodImplAttributes.Runtime

            declaring
                .DefineMethod(
                    "Invoke",
                    MethodAttributes.Public
                    ||| MethodAttributes.Virtual
                    ||| MethodAttributes.HideBySig
                    ||| MethodAttributes.NewSlot,
                    typeof<int>,
                    Type.EmptyTypes
                )
                .SetImplementationFlags
                MethodImplAttributes.Runtime

            declaring

        let define
            (declaring : TypeBuilder)
            (attributes : MethodAttributes)
            (implementation : MethodImplAttributes)
            (generalise : TypeBuilder -> MethodBuilder -> unit)
            : MethodBuilder
            =
            let method =
                declaring.DefinePInvokeMethod (
                    "GetPid",
                    "libSystem.Native",
                    "SystemNative_GetPid",
                    MethodAttributes.Public ||| MethodAttributes.PinvokeImpl ||| attributes,
                    (if attributes.HasFlag MethodAttributes.Static then
                         CallingConventions.Standard
                     else
                         CallingConventions.HasThis),
                    typeof<int>,
                    Type.EmptyTypes,
                    CallingConvention.Winapi,
                    CharSet.Ansi
                )

            method.SetImplementationFlags (MethodImplAttributes.PreserveSig ||| implementation)
            generalise declaring method
            declaring.CreateType () |> ignore<Type>
            method

        let ungeneric (_ : TypeBuilder) (_ : MethodBuilder) : unit = ()

        define (newClass "Static") MethodAttributes.Static MethodImplAttributes.IL ungeneric
        |> ignore<MethodBuilder>

        define (newClass "Instance") MethodAttributes.PrivateScope MethodImplAttributes.IL ungeneric
        |> ignore<MethodBuilder>

        let onDelegate =
            define (newDelegate "Delegate") MethodAttributes.Static MethodImplAttributes.IL ungeneric

        // Reflection calls a P/Invoke through a stub, which reads the convention from the import even of a
        // delegate's; compiled code reads it from the delegate's attribute.
        let caller = modul.DefineType ("DelegateCaller", TypeAttributes.Public)

        let il =
            caller
                .DefineMethod(
                    "GetPid",
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<int>,
                    Type.EmptyTypes
                )
                .GetILGenerator ()

        il.Emit (OpCodes.Call, onDelegate)
        il.Emit OpCodes.Ret
        caller.CreateType () |> ignore<Type>

        define (newClass "Async") MethodAttributes.Static MethodImplAttributes.Async ungeneric
        |> ignore<MethodBuilder>

        define
            (newClass "GenericMethod")
            MethodAttributes.Static
            MethodImplAttributes.IL
            (fun _ method ->
                method.DefineGenericParameters [| "T" |]
                |> ignore<GenericTypeParameterBuilder[]>
            )
        |> ignore<MethodBuilder>

        define
            (newClass "GenericType")
            MethodAttributes.Static
            MethodImplAttributes.IL
            (fun declaring _ ->
                declaring.DefineGenericParameters [| "T" |]
                |> ignore<GenericTypeParameterBuilder[]>
            )
        |> ignore<MethodBuilder>

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    /// Calls the `GetPid` of each type of `image`, an assembly, or of its caller if it has one, and exits with 0 if those that answer the
    /// process id are exactly those of the types its arguments name.
    let private callEach (image : byte[]) : string =
        $$"""
using System;
using System.Collections.Generic;
using System.Reflection;

public static class CallEach
{
    public static int Main(string[] args)
    {
        var assembly = Assembly.Load(Convert.FromBase64String("{{Convert.ToBase64String image}}"));
        var answering = new HashSet<string>();
        foreach (string name in new[] { "Static", "Instance", "Delegate", "Async", "GenericMethod", "GenericType" })
        {
            try
            {
                Type type = assembly.GetType(name + "Caller") ?? assembly.GetType(name, throwOnError: true);
                if (type.IsGenericTypeDefinition) type = type.MakeGenericType(typeof(int));
                MethodInfo method = type.GetMethod("GetPid");
                if (method.IsGenericMethodDefinition) method = method.MakeGenericMethod(typeof(int));
                object receiver = method.IsStatic ? null : Activator.CreateInstance(type);
                if (Environment.ProcessId.Equals(method.Invoke(receiver, null))) answering.Add(name);
            }
            catch (Exception e) when (e is TypeLoadException or BadImageFormatException or TargetInvocationException { InnerException: InvalidProgramException })
            {
            }
        }

        return answering.SetEquals(args) ? 0 : 1;
    }
}
"""

    /// What is unsupported in the P/Invoke that is row `row` of `image`'s MethodDef table.
    let private unsupportedIn (image : byte[]) (row : int) : string list =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use stream = new MemoryStream (image)
        use assembly = Assembly.read loggerFactory (Some "Altered.dll") stream
        NativeDispatch.unsupportedDeclaration assembly (MetadataTokens.MethodDefinitionHandle row)

    /// `image` with `value` for its byte at `offset`.
    let private altered (offset : int) (value : byte) (image : byte[]) : byte[] =
        let image = Array.copy image
        image.[offset] <- value
        image

    /// The offset in an image, whose metadata is `metadata` and begins at `start`, of the first byte of a row.
    let private rowAt (start : int) (metadata : MetadataReader) (table : TableIndex) (row : int) : int =
        start
        + metadata.GetTableMetadataOffset table
        + (row - 1) * metadata.GetTableRowSize table

    /// The one P/Invoke that `metadata` declares, and its row.
    let private onlyPInvoke (metadata : MetadataReader) : MethodDefinition * int =
        metadata.MethodDefinitions
        |> Seq.map (fun handle ->
            metadata.GetMethodDefinition handle,
            MetadataTokens.GetRowNumber (MethodDefinitionHandle.op_Implicit handle : EntityHandle)
        )
        |> Seq.filter (fun (method, _) -> method.Attributes.HasFlag MethodAttributes.PinvokeImpl)
        |> Seq.exactlyOne

    /// The offset in such an image of the first byte of a blob's contents, which must be shorter than 128 bytes, so
    /// that its length is the one byte before.
    let private blobAt (start : int) (metadata : MetadataReader) (blob : BlobHandle) : int =
        start
        + metadata.GetHeapMetadataOffset HeapIndex.Blob
        + MetadataTokens.GetHeapOffset blob
        + 1

    /// CoreCLR reads nearly every bit of a P/Invoke's rows, so a bit that `unsupportedDeclaration` does not know
    /// the meaning of must not be let through.
    [<Test>]
    let ``a P/Invoke with any bit of its metadata altered is unsupported, but for those that change nothing``
        ()
        : unit
        =
        let image =
            Roslyn.compileAssembly
                "Altered"
                OutputKind.DynamicallyLinkedLibrary
                []
                [
                    """
using System.Runtime.InteropServices;

public static class Altered
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetPid")]
    [return: MarshalAs(UnmanagedType.I4)]
    static extern int GetPid();
}
"""
                ]

        use peReader = new PEReader (new MemoryStream (image))
        let metadata = peReader.GetMetadataReader ()
        let start = peReader.PEHeaders.MetadataStartOffset

        let method, row = onlyPInvoke metadata

        let rowAt : TableIndex -> int -> int = rowAt start metadata

        // Without its descriptor the declaration is supported.
        metadata.GetTableRowCount TableIndex.FieldMarshal |> shouldEqual 1
        let marshal = rowAt TableIndex.FieldMarshal 1
        metadata.GetTableRowSize TableIndex.FieldMarshal |> shouldEqual 4
        unsupportedIn image row |> shouldEqual [ "its return value has a `MarshalAs`" ]

        // The row is there, and says nothing: its blob is the empty one.
        unsupportedIn (image |> altered (marshal + 2) 0uy |> altered (marshal + 3) 0uy) row
        |> shouldEqual [ "its return value has a `MarshalAs`" ]

        // The row is of parameter 0x7FF, which there is not, in place of the first.
        let image = image |> altered marshal 0xFFuy |> altered (marshal + 1) 0x0Fuy

        unsupportedIn image row
        |> shouldEqual
            [
                "the flags of its Param row for parameter 0 disagree with the FieldMarshal table on whether it has a `MarshalAs`"
            ]

        // II.22.33: a Param row's Flags is 2 bytes, and its Sequence the next 2.
        metadata.GetTableRowCount TableIndex.Param |> shouldEqual 1
        let parameter = rowAt TableIndex.Param 1
        image.[parameter .. parameter + 1] |> shouldEqual [| 0uy ; 0x20uy |]
        let image = altered (parameter + 1) 0uy image
        unsupportedIn image row |> shouldEqual []

        let accepted (image : byte[]) : bool =
            try
                (unsupportedIn image row).IsEmpty
            with _ ->
                // Reading the assembly refuses some that contradict themselves.
                false

        /// Which of the first `count` bits from `offset` can each be flipped alone, and the declaration still be
        /// accepted.
        let harmless (offset : int) (count : int) : int list =
            [
                for bit in 0 .. count - 1 do
                    let at = offset + bit / 8

                    if accepted (altered at (image.[at] ^^^ (1uy <<< (bit % 8))) image) then
                        yield bit
            ]

        // ECMA-335 II.22.26: a method's RVA is 4 bytes, and its ImplFlags and Flags are 2 each.
        let methodRow = rowAt TableIndex.MethodDef row
        harmless methodRow 48 |> shouldEqual []
        // The accessibility, and `HideBySig`.
        harmless (methodRow + 6) 16 |> shouldEqual [ 0 ; 1 ; 2 ; 7 ]

        // II.22.22: MappingFlags is 2 bytes, and here is for the platform's default convention (II.23.1.8).
        metadata.GetTableRowCount TableIndex.ImplMap |> shouldEqual 1
        let import = rowAt TableIndex.ImplMap 1

        harmless import 16
        |> shouldEqual
            [
                0 // `ExactSpelling`.
                1
                2 // The character set.
                4
                5 // The best-fit mapping.
                6 // `SetLastError`.
                8 // No convention, which means the default.
                9 // Stdcall.
                12
                13 // Whether to throw on an unmappable character.
            ]

        // `In`, `Optional`, and `HasDefault`.
        harmless parameter 16 |> shouldEqual [ 0 ; 4 ; 12 ]
        // The method has no parameter but the return value.
        harmless (parameter + 2) 16 |> shouldEqual []

        let signature = blobAt start metadata method.Signature

        image.[signature] |> shouldEqual 0uy

        // The other conventions of II.23.2.1 that a method may have, and the instance flags.
        [
            for header in [ 0uy ; 1uy ; 2uy ; 3uy ; 4uy ; 5uy ; 9uy ; 0x20uy ; 0x60uy ] do
                if accepted (altered signature header image) then
                    yield header
        ]
        |> shouldEqual [ 0uy ]

    /// The attribute's namespace is empty, and its name is the whole of the name CoreCLR looks for.
    [<Test>]
    let ``an unsupported attribute is recognised however its name is divided`` () : unit =
        let image =
            Roslyn.compileAssembly
                "Altered"
                OutputKind.DynamicallyLinkedLibrary
                []
                [
                    """
using System;
using System.Runtime.InteropServices;

public class PlaceholderAttribute : Attribute { }

public static class Altered
{
    // The import's name puts this string in the metadata.
    [DllImport("libSystem.Native", EntryPoint = "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")]
    [Placeholder]
    static extern int GetPid();
}
"""
                ]

        use peReader = new PEReader (new MemoryStream (image))
        let metadata = peReader.GetMetadataReader ()

        let method, row = onlyPInvoke metadata

        let placeholder =
            metadata.TypeDefinitions
            |> Seq.filter (fun handle ->
                metadata.GetString (metadata.GetTypeDefinition(handle).Name) = "PlaceholderAttribute"
            )
            |> Seq.exactlyOne

        unsupportedIn image row |> shouldEqual []

        // ECMA-335 II.22.37: a type's Flags is 4 bytes, and then its Name is 2 in an image this small.
        metadata.GetHeapSize HeapIndex.String |> shouldBeSmallerThan 0x10000

        let name =
            rowAt
                peReader.PEHeaders.MetadataStartOffset
                metadata
                TableIndex.TypeDef
                (MetadataTokens.GetRowNumber (TypeDefinitionHandle.op_Implicit placeholder : EntityHandle))
            + 4

        let wanted = MetadataTokens.GetHeapOffset (method.GetImport().Name)

        unsupportedIn
            (image
             |> altered name (byte<int> wanted)
             |> altered (name + 1) (byte<int> (wanted >>> 8)))
            row
        |> shouldEqual [ "it is `UnmanagedCallersOnly`" ]

    /// The second and later bytes of a signature of the default convention, and the first thing unsupported in it.
    // One parameter, after a sentinel.
    [<TestCase("01 08 41 08", "its signature has a sentinel, which begins the variable part of an argument list")>]
    // One parameter, pinned.
    [<TestCase("01 08 45 08", "its signature has the type `pinned[int32]`, which is pinned or modified")>]
    // One parameter, of type `void`.
    [<TestCase("01 08 01 08", "it has a parameter of type `void`")>]
    // No parameter, and a returned pointer to a pinned type.
    [<TestCase("00 0F 45 08", "its signature has the type `ptr[pinned[int32]]`, which is pinned or modified")>]
    // No parameter, and a returned type with a modifier, which is the first TypeRef: `modreq`, and `modopt`.
    [<TestCase("00 1F 05 08", "its signature has the type `modified[int32 ; modreq=")>]
    [<TestCase("00 20 05 08", "its signature has the type `modified[int32 ; modopt=")>]
    let ``a P/Invoke whose signature passes more than types is unsupported``
        (signatureBytes : string, expected : string)
        : unit
        =
        let image =
            Roslyn.compileAssembly
                "Altered"
                OutputKind.DynamicallyLinkedLibrary
                []
                [
                    """
using System.Runtime.InteropServices;

public static class Altered
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Kill")]
    static extern int Kill(int pid, int signal);
}
"""
                ]

        use peReader = new PEReader (new MemoryStream (image))
        let metadata = peReader.GetMetadataReader ()

        let method, row = onlyPInvoke metadata

        unsupportedIn image row |> shouldEqual []

        let signature =
            blobAt peReader.PEHeaders.MetadataStartOffset metadata method.Signature

        // ECMA-335 II.23.2.1: the convention, the number of parameters, the return type, and the parameters' types.
        image.[signature .. signature + 4]
        |> shouldEqual [| 0uy ; 2uy ; 8uy ; 8uy ; 8uy |]

        let reasons =
            let bytes = signatureBytes.Replace (" ", "") |> Convert.FromHexString

            let image =
                (image, Array.indexed bytes)
                ||> Array.fold (fun image (index, value) -> altered (signature + 1 + index) value image)

            unsupportedIn image row

        reasons.Head |> shouldContainText expected

    [<Test>]
    let ``a declaration that only hand-written metadata can make, and real .NET refuses, is unsupported`` () : unit =
        let image = fabricatedDeclarations ()
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use stream = new MemoryStream (image)

        use assembly =
            Assembly.read loggerFactory (Some "FabricatedDeclarations.dll") stream

        let expected =
            [
                "Async", [ "its implementation flags are 0x2080, and not `PreserveSig` alone" ]
                "Delegate", [ "its type is a delegate" ]
                "GenericMethod",
                [
                    "its signature begins with the byte 0x10, and not with 0"
                    "it has generic parameters"
                ]
                "GenericType", [ "its type is generic" ]
                "Instance",
                [
                    "its attributes are `Public, PinvokeImpl`"
                    "its signature begins with the byte 0x20, and not with 0"
                ]
                "Static", []
            ]

        [
            for KeyValue (handle, method) in assembly.Methods do
                if method.TryNativeImport.IsSome then
                    yield method.RequiredDeclaringType.Name, NativeDispatch.unsupportedDeclaration assembly handle
        ]
        |> List.sort
        |> shouldEqual expected

        let answering =
            expected
            |> List.choose (fun (name, reasons) -> if reasons.IsEmpty then Some name else None)

        Roslyn.compileAssembly "CallEach" OutputKind.ConsoleApplication [] [ callEach image ]
        |> RealRuntime.executeWithRealRuntime (Array.ofList answering)
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    /// Checks that `expected` says, of each of `declarations attributes`, what is unsupported in it, and whether
    /// a call of it answers the process id on real .NET.
    let private judge (attributes : string) (expected : (string * string list * bool) list) : unit =
        let image =
            Roslyn.compileAssembly "Declarations" OutputKind.ConsoleApplication [] [ declarations attributes ]

        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use stream = new MemoryStream (image)
        use assembly = Assembly.read loggerFactory (Some "Declarations.dll") stream

        let actual =
            [
                for KeyValue (handle, method) in assembly.Methods do
                    if method.TryNativeImport.IsSome then
                        yield method.Name, NativeDispatch.unsupportedDeclaration assembly handle
            ]
            |> List.sort

        let expectedReasons =
            expected |> List.map (fun (name, reasons, _) -> name, reasons) |> List.sort

        List.map fst actual |> shouldEqual (List.map fst expectedReasons)

        // One at a time, so that a failure shows the one that differs.
        for actual, expected in List.zip actual expectedReasons do
            actual |> shouldEqual expected

        let answering =
            expected
            |> List.choose (fun (name, _, answers) -> if answers then Some name else None)

        RealRuntime.executeWithRealRuntime (Array.ofList answering) image
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    /// What `judge` expects whether or not the assembly disables runtime marshalling.
    let private judgedAlike : (string * string list * bool) list =
        let refusesConvention = [ "CoreCLR refuses its calling convention" ]

        [
            "Plain", [], true
            // CoreCLR refuses some types passed so, though none here.
            "Swift", [ "its calling convention is Swift's" ], true
            "PassesValues", [], true
            "PassesPointers", [], true
            "Cdecl", [], true
            "Stdcall", [], true
            "Thiscall", [], true
            "MemberFunction", [], true
            "NoPreserveSig", [ "its implementation flags are 0x0000, and not `PreserveSig` alone" ], false
            "TakesVariableArguments", [ "its signature begins with the byte 0x05, and not with 0" ], false
            "Synchronized", [ "its implementation flags are 0x00a0, and not `PreserveSig` alone" ], false
            "ThiscallWithoutArguments", refusesConvention, false
            "Fastcall", refusesConvention, false
            "TwoConventions", refusesConvention, false
            "CallersOnly", [ "it is `UnmanagedCallersOnly`" ], false
        ]

    [<Test>]
    let ``a declaration that real .NET marshals or refuses is unsupported`` () : unit =
        judgedAlike
        @ [
            "SetsLastError", [], true
            "PassesByref", [], true
            "PassesOut", [], true
            "PassesOutString", [ "its parameter 1 is `Out`, and is not a byref" ], false
            "PassesString", [], true
            "PassesArray", [], true
            "PassesClass", [], true
            // The native ignores the locale that CoreCLR passes it in the place of the argument.
            "PassesLocale", [ "it has an `LCIDConversion`" ], true
            // The descriptor changes nothing here, but is refused without asking whether it does.
            "MarshalsReturnAsItself", [ "its return value has a `MarshalAs`" ], true
            "MarshalsReturn", [ "its return value has a `MarshalAs`" ], false
            "MarshalsParameter", [ "its parameter 2 has a `MarshalAs`" ], false
        ]
        |> judge ""

    [<Test>]
    let ``a declaration that real .NET refuses without runtime marshalling is unsupported`` () : unit =
        let passes (ty : string) : string list =
            [
                $"it passes the type `%s{ty}`, and its assembly disables runtime marshalling"
            ]

        judgedAlike
        @ [
            "SetsLastError",
            [
                "it says `SetLastError = true`, and its assembly disables runtime marshalling"
            ],
            false
            "PassesByref", passes "byref[int32]", false
            "PassesOut", passes "byref[int32]" @ passes "byref[int32]", false
            "PassesOutString", passes "string", false
            "PassesString", passes "string", false
            "PassesArray", passes "arr[int32]", false
            "PassesClass", passes "ref[System.Action]", false
            "PassesLocale", [ "it has an `LCIDConversion`" ], false
            "MarshalsReturnAsItself", [], true
            "MarshalsReturn", [], true
            "MarshalsParameter", [], true
        ]
        |> judge "[assembly: DisableRuntimeMarshalling]"

    [<Test>]
    let ``the only unsupported P/Invokes a framework declares are Swift's, which have no handler`` () : unit =
        let unsupported =
            declaredNatives.Force ()
            |> Seq.filter (fun native -> native.UnsupportedDeclaration <> [])
            |> List.ofSeq

        unsupported |> List.isEmpty |> shouldEqual false

        for native in unsupported do
            (native.Identity, native.UnsupportedDeclaration)
            |> shouldEqual (native.Identity, [ "its calling convention is Swift's" ])

            isImplemented native |> shouldEqual false

    /// The handler would answer the process id. Real .NET takes that for a successful HRESULT, and the call
    /// returns 0.
    [<Test>]
    let ``a guest calling an unsupported declaration is refused before its handler runs`` () : unit =
        let source =
            """
using System.Runtime.InteropServices;

public static class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetPid", PreserveSig = false)]
    private static extern int GetPid();

    public static int Main(string[] args)
    {
        return GetPid() == 0 ? 1 : 2;
    }
}
"""

        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compile [ source ])

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let name = "NoPreserveSig.cs"

        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
                |> ignore<RunEnd>
            )

        exc.Message
        |> shouldContainText "SystemNative_GetPid: refusing the declaration PawPrintTestAssembly .Program::GetPid"

        exc.Message
        |> shouldContainText "its implementation flags are 0x0000, and not `PreserveSig` alone"
