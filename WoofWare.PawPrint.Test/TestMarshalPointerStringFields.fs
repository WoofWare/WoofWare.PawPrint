namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The struct-marshal plan of a `string` field whose native form is a pointer: which encoding it
/// picks, with which best-fit flags, and which structs it refuses; and that marshalling and
/// destroying such a struct frees every string it allocates, which no guest can observe.
/// `sourcesPure/MarshalStructurePointerStringField.cs` covers the rest of what running the plan does.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMarshalPointerStringFields =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private ansi (bestFit : bool) (throwOnUnmappableChar : bool) : StructMarshalFieldKind =
        StructMarshalFieldKind.AnsiStringPointer (bestFit, throwOnUnmappableChar)

    let private utf16 = StructMarshalFieldKind.Utf16StringPointer
    let private utf8 = StructMarshalFieldKind.Utf8StringPointer

    /// Structs of one string field, and the conversion CoreCLR gives each. The flags have no host
    /// oracle, since off Windows CoreLib's ANSI conversion ignores them.
    let private kindCases : (string * string * StructMarshalFieldKind) list =
        [
            for charSet in [ CharSet.Ansi ; CharSet.Auto ; CharSet.Unicode ] do
                let byCharSet = if charSet = CharSet.Unicode then utf16 else ansi true false

                for descriptor, expected in
                    [
                        "", byCharSet
                        "[MarshalAs(UnmanagedType.LPStr)] ", ansi true false
                        "[MarshalAs(UnmanagedType.LPWStr)] ", utf16
                        "[MarshalAs(UnmanagedType.LPTStr)] ", utf16
                        "[MarshalAs(UnmanagedType.LPUTF8Str)] ", utf8
                    ] do
                    let suffix = descriptor |> String.filter Char.IsLetterOrDigit
                    let name = $"Kind%O{charSet}%s{suffix}"

                    yield
                        name,
                        $"[StructLayout(LayoutKind.Sequential, CharSet = CharSet.%O{charSet})] public struct %s{name} {{ %s{descriptor}public string S; }}",
                        expected

            yield "NoBestFit", "[BestFitMapping(false)] public struct NoBestFit { public string S; }", ansi false false

            yield
                "Throws",
                "[BestFitMapping(false, ThrowOnUnmappableChar = true)] public struct Throws { public string S; }",
                ansi false true
        ]

    /// Structs in which a string's native form shares bytes with another field, and the refusal of each.
    let private overlapCases : (string * string * string) list =
        [
            // The managed fields do not overlap: a `bool` is four bytes in its native form.
            "WideBool",
            "[FieldOffset(5)] public bool B; [FieldOffset(8)] public string S;",
            "field S is a string whose native pointer overlaps the bytes of field B"

            // One object reference may overlap another, and then neither field's value can be read.
            "SamePointer",
            "[FieldOffset(8)] public string S; [FieldOffset(8)] public string T;",
            "field S is a string whose native pointer overlaps the bytes of field T"

            "SameFixed",
            "[FieldOffset(0)] [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string S; [FieldOffset(0)] [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string T;",
            "field S is a ByValTStr whose native bytes overlap those of field T"
        ]

    /// Structs holding an instantiation of a generic struct, and the size of each, or
    /// `None` if it is refused. A generic struct cannot itself be passed to `Marshal.SizeOf<T>`.
    let private genericSource : string =
        """
public struct Written<T> { public T F; }
public struct WrittenFixed<T> { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public T F; }
public struct WrittenArray<T> { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public T[] F; }
public struct WrittenGrid<T> { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public T[,] F; }
public struct WrittenNumeric<T> { [MarshalAs(UnmanagedType.I4)] public T F; }
public struct WrittenError<T> { [MarshalAs(UnmanagedType.Error)] public T F; }
public struct WrittenErrorArray<T> { [MarshalAs(UnmanagedType.Error)] public T[] F; }
public struct WrittenFixedArray<T> { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public T[] F; }
public struct WrittenMalformed<T> { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 0x1234567)] public T F; }
public struct Unrelated<T> { public string F; public int I; }
public struct HoldsWritten { public Written<string> G; }
public struct HoldsWrittenFixed { public WrittenFixed<string> G; }
public struct HoldsFixedOfArray { public WrittenFixed<int[]> G; }
public struct HoldsWrittenArray { public WrittenArray<string> G; }
public struct HoldsWrittenGrid { public WrittenGrid<string> G; }
public struct HoldsIntGrid { public WrittenGrid<int> G; }
public struct HoldsObject { public Written<object> G; }
public struct HoldsObjectFixed { public WrittenFixed<object> G; }
public struct HoldsObjectArray { public WrittenArray<object> G; }
public struct HoldsWrittenNumeric { public WrittenNumeric<string> G; public int I; }
public struct HoldsWrittenError { public WrittenError<string> G; public byte B; }
public struct HoldsWrittenErrorArray { public WrittenErrorArray<string> G; public byte B; }
public struct HoldsWrittenFixedArray { public WrittenFixedArray<string> G; public byte B; }
public struct HoldsWrittenMalformed { public WrittenMalformed<string> G; public byte B; }
public struct HoldsIntArray { public WrittenArray<int> G; }
public struct HoldsUnrelated { public Unrelated<string> G; }
"""

    let private genericCases : (string * int option) list =
        [
            "HoldsWritten", None
            "HoldsWrittenFixed", None
            // Illegal by itself, but it shares its layout with the instantiation at `string`.
            "HoldsFixedOfArray", None
            "HoldsWrittenArray", None
            "HoldsWrittenGrid", None
            // CoreCLR finds these illegal if it lays them out first, and otherwise need not.
            "HoldsObject", None
            "HoldsObjectFixed", None
            "HoldsObjectArray", None
            // These fields are illegal whichever reference type the parameter is, so in either order:
            // none has a numeric native form, no array is a fixed string, and a malformed descriptor
            // is refused before the field's type is read.
            "HoldsWrittenNumeric", Some 8
            "HoldsWrittenError", Some 2
            "HoldsWrittenErrorArray", Some 2
            "HoldsWrittenFixedArray", Some 2
            "HoldsWrittenMalformed", Some 2
            "HoldsIntArray", Some 12
            "HoldsIntGrid", Some 12
            "HoldsUnrelated", Some 16
        ]

    /// Structs which CoreCLR refuses to load, because of where they place a string's managed reference.
    let private unloadableCases : (string * string) list =
        [
            "Misaligned", "[FieldOffset(1)] public string S;"
            "MisalignedNested", "[FieldOffset(4)] public Unrelated<int> S;"
            "Overlapped", "[FieldOffset(8)] public string S; [FieldOffset(8)] public long L;"
            "PartlyOverlapped", "[FieldOffset(12)] public int I; [FieldOffset(8)] public string S;"
        ]

    /// `image` with the blob of `WrittenMalformed`'s descriptor corrupted in a way C# cannot spell:
    /// its `SizeConst` becomes a byte that starts no compressed integer.
    let private corruptDescriptor (image : byte array) : byte array =
        // NATIVE_TYPE_FIXEDSYSSTRING, then 0x1234567 as a compressed integer.
        let blob = [| 0x17uy ; 0xC1uy ; 0x23uy ; 0x45uy ; 0x67uy |]

        let sites =
            image
            |> Array.windowed blob.Length
            |> Array.indexed
            |> Array.filter (fun (_, window) -> window = blob)
            |> Array.map fst

        match sites with
        | [| site |] -> image |> Array.updateAt (site + 1) 0xFFuy
        | sites -> failwith $"expected one descriptor to corrupt, found %d{sites.Length}"

    let private corpusBytes : byte array =
        let body =
            [
                yield genericSource

                for _, source, _ in kindCases do
                    yield source

                for name, fields in
                    (overlapCases |> List.map (fun (name, fields, _) -> name, fields))
                    @ unloadableCases do
                    yield $"[StructLayout(LayoutKind.Explicit)] public struct %s{name} {{ %s{fields} }}"
            ]
            |> String.concat "\n"

        Roslyn.compileAssembly
            "PawPrint.MarshalPointerString"
            Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
            []
            [ $"using System.Runtime.InteropServices;\n%s{body}\n" ]
        |> corruptDescriptor

    let private corpusAssembly : DumpedAssembly =
        use stream = new MemoryStream (corpusBytes)
        AssemblyApi.read loggerFactory (Some "PawPrint.MarshalPointerString.dll") stream

    let private baseState : IlMachineState =
        let dirs =
            ImmutableArray.CreateRange [ Path.GetDirectoryName HostImage.coreLibPath ]

        let state =
            IlMachineState.initial loggerFactory dirs HostImage.nativeRuntime corelib

        { state with
            TypeSystem =
                { state.TypeSystem with
                    ConcreteTypes = Corelib.concretizeAll state.TypeSystem._LoadedAssemblies bct AllConcreteTypes.Empty
                }
        }
            .WithLoadedAssembly
            corpusAssembly

    let private zeroOf (name : string) : IlMachineState * CliType =
        let typeInfo =
            corpusAssembly.TypeDefs
            |> Seq.map (fun kvp -> kvp.Value)
            |> Seq.filter (fun ti -> ti.Name = name)
            |> Seq.exactlyOne

        let state, handle =
            IlMachineTypeResolution.concretizeType
                loggerFactory
                bct
                baseState
                typeInfo.AssemblyFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (typeInfo.Identity, System.Reflection.Metadata.SignatureTypeKind.ValueType))

        let zero, state = IlMachineState.cliTypeZeroOfHandle state bct handle
        state, zero

    let private planOf (name : string) : Result<StructMarshalPlan, MarshalSizeError> =
        let state, zero = zeroOf name
        StructMarshalStub.tryComputePlan state.TypeSystem.ConcreteTypes state.TypeSystem._LoadedAssemblies bct zero

    [<Test>]
    let ``The encoding follows the field's descriptor, then the struct's CharSet`` () : unit =
        for name, _, expected in kindCases do
            match planOf name with
            | Result.Ok plan -> plan.Steps |> List.map _.Kind |> shouldEqual [ expected ]
            | Result.Error err -> failwith $"%s{name}: expected a marshal plan, got %s{err.Reason}"

    [<Test>]
    let ``A string whose native form overlaps another field is refused`` () : unit =
        for name, _, expected in overlapCases do
            match planOf name with
            | Result.Error (MarshalSizeError.NotImplemented reason) -> reason |> shouldContainText expected
            | actual -> failwith $"%s{name}: expected a refusal, got %A{actual}"

    [<Test>]
    let ``A struct that CoreCLR cannot load has no size`` () : unit =
        for name, _ in unloadableCases do
            let state, zero = zeroOf name

            match
                CliType.TryComputeMarshalSize state.TypeSystem.ConcreteTypes state.TypeSystem._LoadedAssemblies bct zero
            with
            | Result.Error (MarshalSizeError.NotImplemented reason) ->
                reason |> shouldContainText "S holds an object reference"
            | actual -> failwith $"%s{name}: expected a refusal, got %A{actual}"

    // On real .NET 10, the size of a struct holding a `Written<string>` changes if one holding a
    // `Written<object>` was laid out first.
    [<Test>]
    let ``A field declared as a type parameter is refused when that is a reference type`` () : unit =
        let mismatches =
            genericCases
            |> List.choose (fun (name, expected) ->
                let state, zero = zeroOf name

                match
                    CliType.TryComputeMarshalSize
                        state.TypeSystem.ConcreteTypes
                        state.TypeSystem._LoadedAssemblies
                        bct
                        zero,
                    expected
                with
                | Result.Ok size, Some expected when size.Size = expected -> None
                | Result.Error (MarshalSizeError.NotImplemented reason), None when
                    reason.Contains ("one native layout for every reference type", StringComparison.Ordinal)
                    ->
                    None
                | actual, _ -> Some $"%s{name}: expected %O{expected}, got %A{actual}"
            )

        mismatches |> shouldEqual []

    /// A guest that runs `body` `iterations` times.
    let private leakSource (iterations : int) (body : string) : string =
        $$"""
using System;
using System.Runtime.InteropServices;

public class Program
{
    struct Strings
    {
        public string S;
        [MarshalAs(UnmanagedType.LPWStr)] public string W;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string U;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string Fixed;
    }

    public static int Main(string[] args)
    {
        IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<Strings>());
        var value = new Strings { S = "s", W = "w", U = "u", Fixed = "f" };
        for (int i = 0; i < {{iterations}}; i++)
        {
            {{body}}
        }
        Marshal.FreeHGlobal(ptr);
        return 0;
    }
}
"""

    /// How many native allocations are live when a guest running `body` that many times ends.
    let private liveBlocksAfter (iterations : int) (body : string) : int =
        let name = "MarshalPointerStringLeak.cs"
        let image = Roslyn.compile [ leakSource iterations body ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let runtimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let outcome =
            BoundedRun.runWith
                loggerFactory
                BoundedRun.defaultMaxSteps
                name
                (Some name)
                peImage
                (HostConfig.Default runtimes)
            |> ExpectRun.ended

        match outcome with
        | RunOutcome.NormalExit (state, _, _) ->
            state.LatchedExitCode |> shouldEqual 0

            IlMachineState.getNativeMemoryPool state |> NativeMemoryPool.liveBlockCount
        | other -> failwith $"expected the guest to exit normally, got %O{other}"

    let private marshal = "Marshal.StructureToPtr(value, ptr, false);"

    /// `body`, and how many allocations each iteration of it leaves live.
    let private leakCases : (string * string * int) list =
        [
            // The control: a guest that never destroys the structure leaks its three strings.
            "marshal alone", marshal, 3
            "marshal then destroy", marshal + "Marshal.DestroyStructure<Strings>(ptr);", 0
            "replace then destroy",
            marshal
            + "Marshal.StructureToPtr(value, ptr, true); Marshal.DestroyStructure<Strings>(ptr);",
            0
            // The fixed string is declared last and does not fit, so its conversion throws.
            "a conversion that throws",
            "value.Fixed = \"\\u20AC\\u20AC\"; try { Marshal.StructureToPtr(value, ptr, false); return 1; } catch (ArgumentException) { }",
            0
        ]

    [<Test>]
    let ``Each native string is freed with its structure`` () : unit =
        leakCases
        |> List.map (fun (name, body, _) ->
            let once = liveBlocksAfter 1 body
            let fourTimes = liveBlocksAfter 4 body
            name, fourTimes - once
        )
        |> shouldEqual (leakCases |> List.map (fun (name, _, perIteration) -> name, 3 * perIteration))
