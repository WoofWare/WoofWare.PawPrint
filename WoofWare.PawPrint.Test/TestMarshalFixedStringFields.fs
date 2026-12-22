namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The struct-marshal plan of a `[MarshalAs(UnmanagedType.ByValTStr)] string` field: which
/// conversion it picks, with which length and best-fit flags, and which structs it refuses.
/// `sourcesPure/MarshalStructureFixedStringField.cs` covers what running the plan does.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMarshalFixedStringFields =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    /// A string of `SizeConst` characters at offset 0, and an `int` at offset 8, which the string's
    /// native form reaches if it is longer than eight bytes.
    type private OverlapShape =
        {
            Name : string
            CharSet : CharSet
            SizeConst : int
            StringFirst : bool
        }

        member this.StringBytes : int =
            match this.CharSet with
            | CharSet.Unicode -> 2 * this.SizeConst
            | _ -> this.SizeConst

        member this.Overlaps : bool = this.StringBytes > 8

    let private overlapShapes : OverlapShape list =
        [
            for charSet in [ CharSet.Ansi ; CharSet.Auto ; CharSet.Unicode ] do
                for sizeConst in 1..16 do
                    for stringFirst in [ true ; false ] do
                        yield
                            {
                                Name = $"Overlap%O{charSet}%d{sizeConst}%b{stringFirst}"
                                CharSet = charSet
                                SizeConst = sizeConst
                                StringFirst = stringFirst
                            }
        ]

    let private renderOverlap (shape : OverlapShape) : string =
        let s =
            $"[FieldOffset(0)] [MarshalAs(UnmanagedType.ByValTStr, SizeConst = %d{shape.SizeConst})] public string S;"

        let i = "[FieldOffset(8)] public int I;"
        let fields = if shape.StringFirst then $"%s{s} %s{i}" else $"%s{i} %s{s}"

        $"[StructLayout(LayoutKind.Explicit, CharSet = CharSet.%O{shape.CharSet})] public struct %s{shape.Name} {{ %s{fields} }}"

    /// Structs of one string field, and the conversion CoreCLR gives each. The flags have no host
    /// oracle, since off Windows CoreLib's ANSI conversion ignores them.
    let private kindCases : (string * string * StructMarshalFieldKind) list =
        [
            "Plain",
            "public struct Plain { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 5)] public string S; }",
            StructMarshalFieldKind.FixedAnsiString (5, true, false)

            "NoBestFit",
            "[BestFitMapping(false)] public struct NoBestFit { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 6)] public string S; }",
            StructMarshalFieldKind.FixedAnsiString (6, false, false)

            "Throws",
            "[BestFitMapping(false, ThrowOnUnmappableChar = true)] public struct Throws { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 7)] public string S; }",
            StructMarshalFieldKind.FixedAnsiString (7, false, true)

            "Auto",
            "[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] public struct Auto { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string S; }",
            StructMarshalFieldKind.FixedAnsiString (8, true, false)

            "Unicode",
            "[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct Unicode { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 9)] public string S; }",
            StructMarshalFieldKind.FixedUtf16String 9
        ]

    let private corpusBytes : byte array =
        let body =
            (overlapShapes |> List.map renderOverlap)
            @ (kindCases |> List.map (fun (_, source, _) -> source))
            |> String.concat "\n"

        Roslyn.compileAssembly
            "PawPrint.MarshalFixedString"
            Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
            []
            [ $"using System.Runtime.InteropServices;\n%s{body}\n" ]

    let private corpusAssembly : DumpedAssembly =
        use stream = new MemoryStream (corpusBytes)
        AssemblyApi.read loggerFactory (Some "PawPrint.MarshalFixedString.dll") stream

    let private corpusRuntimeAssembly : System.Reflection.Assembly =
        System.Reflection.Assembly.Load corpusBytes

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

    let private planOf (name : string) : Result<StructMarshalPlan, MarshalSizeError> =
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

        StructMarshalStub.tryComputePlan state.TypeSystem.ConcreteTypes state.TypeSystem._LoadedAssemblies bct zero

    [<Test>]
    let ``The conversion follows the struct's CharSet, SizeConst and BestFitMapping`` () : unit =
        for name, _, expected in kindCases do
            match planOf name with
            | Result.Ok plan -> plan.Steps |> List.map _.Kind |> shouldEqual [ expected ]
            | Result.Error err -> failwith $"%s{name}: expected a marshal plan, got %s{err.Reason}"

    [<Test>]
    let ``A string is refused exactly where its native form overlaps another field`` () : unit =
        for shape in overlapShapes do
            match planOf shape.Name, shape.Overlaps with
            | Result.Ok plan, false -> plan.Steps.Length |> shouldEqual 2
            | Result.Error (MarshalSizeError.NotImplemented reason), true ->
                reason
                |> shouldContainText "field S is a ByValTStr whose native bytes overlap those of field I"
            | actual, _ -> failwith $"%s{renderOverlap shape}: unexpected plan %A{actual}"

    /// Why the overlap is refused: real .NET writes the string only as far as its terminator, so an
    /// `int` marshalled before it survives beyond that.
    [<Test>]
    let ``Real .NET leaves an overlapped field's bytes beyond the string's terminator`` () : unit =
        for shape in
            overlapShapes
            |> List.filter (fun shape -> shape.Overlaps && not shape.StringFirst) do
            let t = corpusRuntimeAssembly.GetType (shape.Name, true)
            let boxed = Activator.CreateInstance t
            t.GetField("S").SetValue (boxed, "a")
            t.GetField("I").SetValue (boxed, 0x01020304)
            let buffer = Marshal.AllocHGlobal (Marshal.SizeOf t)

            try
                Marshal.StructureToPtr (boxed, buffer, false)
                Marshal.ReadInt32 (buffer, 8) |> shouldEqual 0x01020304
                Marshal.ReadByte (buffer, 0) |> shouldEqual (byte 'a')
            finally
                Marshal.FreeHGlobal buffer
