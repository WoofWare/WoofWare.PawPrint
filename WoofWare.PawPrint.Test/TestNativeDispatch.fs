namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.IO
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

    /// One P/Invoke for each way a declaration can have CoreCLR do more than pass each argument and the
    /// result as its type says, and some that have it do no more.
    let private declarations : string =
        """
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static unsafe class Declarations
{
    [DllImport("lib")] public static extern int Plain(int x, byte* p);
    [DllImport("lib", SetLastError = true, EntryPoint = "Other")] public static extern int SetsLastError();
    [DllImport("lib", CallingConvention = CallingConvention.Cdecl)] public static extern int Cdecl();
    [DllImport("lib"), SuppressGCTransition] public static extern int SuppressesTransition();

    [DllImport("lib", PreserveSig = false)] public static extern int NoPreserveSig();
    [DllImport("lib")] [return: MarshalAs(UnmanagedType.I4)] public static extern int MarshalsReturn();
    [DllImport("lib")] public static extern int MarshalsParameter(int x, [MarshalAs(UnmanagedType.I2)] int y);
    [DllImport("lib"), LCIDConversion(0)] public static extern int PassesLocale();
    [DllImport("lib")] public static extern int TakesVariableArguments(__arglist);
    [DllImport("lib"), MethodImpl(MethodImplOptions.Synchronized)] public static extern int Synchronized();
    [DllImport("lib"), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })] public static extern int Swift();
    [DllImport("lib"), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvMemberFunction) })] public static extern int Member();
    [DllImport("lib"), UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl), typeof(CallConvStdcall) })] public static extern int TwoConventions();
    [DllImport("lib"), UnmanagedCallConv(CallConvs = null)] public static extern int NullConventions();
}
"""

    [<Test>]
    let ``a declaration that has CoreCLR do more than pass values is unsupported`` () : unit =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory

        use image =
            new MemoryStream (
                Roslyn.compileAssembly "Declarations" OutputKind.DynamicallyLinkedLibrary [] [ declarations ]
            )

        use assembly = Assembly.read loggerFactory (Some "Declarations.dll") image

        [
            for KeyValue (handle, method) in assembly.Methods do
                if method.TryNativeImport.IsSome then
                    yield method.Name, NativeDispatch.unsupportedDeclaration assembly handle
        ]
        |> Map.ofList
        |> shouldEqual (
            Map.ofList
                [
                    "Plain", []
                    "SetsLastError", []
                    "Cdecl", []
                    "SuppressesTransition", []
                    "NoPreserveSig", [ "it says `PreserveSig = false`" ]
                    "MarshalsReturn", [ "its return value has a `MarshalAs`" ]
                    "MarshalsParameter", [ "its parameter 2 has a `MarshalAs`" ]
                    "PassesLocale", [ "it has an `LCIDConversion`" ]
                    "TakesVariableArguments", [ "it takes a variable argument list" ]
                    "Synchronized", [ "it is synchronized" ]
                    "Swift", []
                    "Member", []
                    "TwoConventions", [ "CoreCLR refuses the calling conventions it names" ]
                    "NullConventions", [ "CoreCLR refuses the calling conventions it names" ]
                ]
        )

    /// Dispatch refuses an unsupported declaration outside CoreLib, so no framework assembly but CoreLib
    /// may have one.
    [<Test>]
    let ``CoreLib alone of the framework declares P/Invokes that dispatch would refuse of a guest`` () : unit =
        declaredNatives.Force ()
        |> Seq.filter (fun native -> native.UnsupportedDeclaration <> [])
        |> Seq.map (fun native -> native.Assembly, native.Identity, native.UnsupportedDeclaration)
        |> Set.ofSeq
        |> shouldEqual (
            [
                NativeIdentity.CoreLib (TabulatedNative.QCall "ThreadNative_SetPriority")
                NativeIdentity.PInvoke ("libSystem.Globalization.Native", "GlobalizationNative_ChangeCase")
                NativeIdentity.PInvoke ("libSystem.Globalization.Native", "GlobalizationNative_ChangeCaseInvariant")
                NativeIdentity.PInvoke ("libSystem.Globalization.Native", "GlobalizationNative_ChangeCaseTurkish")
            ]
            |> List.map (fun identity -> "System.Private.CoreLib", identity, [ "its return value has a `MarshalAs`" ])
            |> Set.ofList
        )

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

        exc.Message |> shouldContainText "it says `PreserveSig = false`"
