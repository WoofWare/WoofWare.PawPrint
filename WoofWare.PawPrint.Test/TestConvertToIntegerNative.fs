namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Globalization
open System.Numerics
open System.Reflection.PortableExecutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// `double.ConvertToIntegerNative<T>` and `float.ConvertToIntegerNative<T>`, whose result for NaN
/// or an out-of-range value is the architecture's (`JitTarget.ofCoreLib`).
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestConvertToIntegerNative =

    let private coffMachine (path : string) : Machine =
        use stream = File.OpenRead path
        use reader = new PEReader (stream)
        reader.PEHeaders.CoffHeader.Machine

    /// The values the guest converts: zeroes, NaNs, infinities, fractions, and each integer type's
    /// bounds with their neighbours, of both signs.
    let private guestInputs : float list =
        let bounds =
            [ 7 ; 8 ; 15 ; 16 ; 31 ; 32 ; 63 ; 64 ]
            |> List.map (fun k -> Math.Pow (2.0, float k))

        let around (b : float) : float list =
            [ b - 1.0 ; b - 0.5 ; Math.BitDecrement b ; b ; Math.BitIncrement b ; b + 0.5 ]

        let magnitudes = bounds |> List.collect around

        [
            BitConverter.UInt64BitsToDouble 0x7FF8000000000000UL
            BitConverter.UInt64BitsToDouble 0xFFF8000000000000UL
            Double.PositiveInfinity
            Double.NegativeInfinity
            0.0
            -0.0
            0.5
            -0.5
            1.0
            -1.0
            3.75
            -3.75
            300.7
            -300.7
            yield! magnitudes
            yield! magnitudes |> List.map (fun x -> -x)
        ]
        |> List.distinctBy BitConverter.DoubleToInt64Bits

    let private csharpName (result : PrimitiveInteger) : string =
        match result with
        | PrimitiveInteger.SByte -> "sbyte"
        | PrimitiveInteger.Byte -> "byte"
        | PrimitiveInteger.Int16 -> "short"
        | PrimitiveInteger.UInt16 -> "ushort"
        | PrimitiveInteger.Char -> "char"
        | PrimitiveInteger.Int32 -> "int"
        | PrimitiveInteger.UInt32 -> "uint"
        | PrimitiveInteger.Int64 -> "long"
        | PrimitiveInteger.UInt64 -> "ulong"
        | PrimitiveInteger.IntPtr -> "nint"
        | PrimitiveInteger.UIntPtr -> "nuint"

    /// `value` as a C# expression of type `result`.
    let private literal (result : PrimitiveInteger) (value : BigInteger) : string =
        // The host's culture may spell a minus sign as something C# does not lex as one.
        let digits = value.ToString CultureInfo.InvariantCulture

        let number =
            if value > BigInteger Int64.MaxValue then
                $"%s{digits}UL"
            else
                $"%s{digits}L"

        $"unchecked((%s{csharpName result})(%s{number}))"

    /// A CPU on which the JIT may use AVX-512: `Avx512F.IsSupported` is true.
    let private avx512Profile : HardwareIntrinsicsProfile =
        {
            IsSupported =
                Set.singleton
                    {
                        Namespace = "System.Runtime.Intrinsics.X86"
                        Path = [ "Avx512F" ]
                    }
            IsHardwareAccelerated = Set.empty
        }

    /// A guest that converts each of `guestInputs`, and its narrowing to float32, to every
    /// `PrimitiveInteger`, and returns 0 if every result is what `ruleFor` says for the CPU it runs
    /// on, or 1 after naming the first that is not. It asks `Avx512F.IsSupported` which CPU that is,
    /// as the JIT's choice of instruction does. The inputs are read from arrays, so no compiler sees
    /// a constant argument to fold.
    let private guest (ruleFor : HardwareIntrinsicsProfile -> PrimitiveInteger -> NativeFloatConversion) : string =
        let doubles =
            guestInputs
            |> List.map (fun x -> $"BitConverter.Int64BitsToDouble(%d{BitConverter.DoubleToInt64Bits x}L)")
            |> String.concat ", "

        let singles =
            guestInputs
            |> List.map (fun x -> $"BitConverter.Int32BitsToSingle(%d{BitConverter.SingleToInt32Bits (float32 x)})")
            |> String.concat ", "

        let checksOf (cpu : string) (profile : HardwareIntrinsicsProfile) (result : PrimitiveInteger) : string =
            let rule = ruleFor profile result
            let name = csharpName result

            [
                for i, x in List.indexed guestInputs do
                    let expected = literal result (TestFloatToInteger.referenceNative rule x)

                    $"        if (double.ConvertToIntegerNative<%s{name}>(D[%d{i}]) != %s{expected}) return Fail(\"%s{cpu} double %s{name} D[%d{i}]\");"

                    let expected =
                        literal result (TestFloatToInteger.referenceNative rule (float (float32 x)))

                    $"        if (float.ConvertToIntegerNative<%s{name}>(F[%d{i}]) != %s{expected}) return Fail(\"%s{cpu} float %s{name} F[%d{i}]\");"
            ]
            |> String.concat "\n"

        let cpus =
            [ "Scalar", HardwareIntrinsicsProfile.ScalarOnly ; "Avx512", avx512Profile ]

        let methods =
            [
                for cpu, profile in cpus do
                    for result in PrimitiveInteger.all do
                        $"    static int Check%s{cpu}%A{result}()\n    {{\n%s{checksOf cpu profile result}\n        return 0;\n    }}"
            ]
            |> String.concat "\n\n"

        let callsFor (cpu : string) : string =
            PrimitiveInteger.all
            |> List.map (fun result -> $"            if (Check%s{cpu}%A{result}() != 0) return 1;")
            |> String.concat "\n"

        let avx512Calls = callsFor "Avx512"
        let scalarCalls = callsFor "Scalar"

        let calls =
            $"        if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported)\n        {{\n%s{avx512Calls}\n        }}\n        else\n        {{\n%s{scalarCalls}\n        }}"

        $"""using System;

public class Program
{{
    static readonly double[] D = new double[] {{ %s{doubles} }};
    static readonly float[] F = new float[] {{ %s{singles} }};

    static int Fail(string check)
    {{
        Console.WriteLine("ConvertToIntegerNative check failed: " + check);
        return 1;
    }}

%s{methods}

    public static int Main(string[] args)
    {{
%s{calls}
        return 0;
    }}
}}
"""

    /// Real dotnet, on the framework under test, converts as `NativeFloatConversion.ofJit` says for
    /// the architecture its CoreLib names and the CPU its own process reports. `PAWPRINT_TEST_RUNTIME`
    /// selects the runtime whose JIT this holds to the rule, which the host properties in
    /// `TestFloatToInteger` cannot do because they run on the test host's own.
    [<Test>]
    let ``real dotnet converts as its CoreLib's architecture and its CPU say`` () : unit =
        let target =
            match NativeRuntimeMachine.ofCoreLibMachine (coffMachine (FrameworkUnderTest.coreLibPath ())) with
            | Some native -> JitTarget.ofNativeRuntime native
            | None ->
                failwith $"the framework under test's CoreLib %s{FrameworkUnderTest.coreLibPath ()} names no JIT target"

        let ruleFor = NativeFloatConversion.ofJit (FrameworkUnderTest.runtime ()) target

        match RealRuntime.executeWithRealRuntime [||] (Roslyn.compile [ guest ruleFor ]) with
        | RealRuntimeResult.NormalExit exitCode -> exitCode |> shouldEqual 0
        | other -> failwith $"expected the guest to exit normally on real dotnet, got %A{other}"

    /// Fails unless the guest exited 0, naming the check it reports failing if it did not.
    let private expectAllChecksPassed (outcome : RunOutcome) : unit =
        match outcome with
        | RunOutcome.NormalExit (state, _, _)
        | RunOutcome.ProcessExit (state, _, _) ->
            if state.LatchedExitCode <> 0 then
                let stdout =
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Array.ofSeq
                    |> Text.Encoding.UTF8.GetString

                failwith $"the guest exited %d{state.LatchedExitCode}, writing: %s{stdout}"
        | other -> failwith $"expected the guest to terminate cleanly, got %O{other}"

    let private flavours : TestCaseData list =
        [
            TestCaseData(SimulatedUnixPlatform.linuxX64, JitTarget.X64).SetArgDisplayNames ("linuxX64", "x64")
            TestCaseData(SimulatedUnixPlatform.macOsArm64, JitTarget.Arm64).SetArgDisplayNames ("macOsArm64", "Arm64")
        ]

    /// A guest runs on its kernel flavour's pack, whose CoreLib names the JIT target whose
    /// conversions it gets, on any host, and on the CPU its run's `HardwareIntrinsicsProfile`
    /// describes.
    [<TestCaseSource(nameof flavours)>]
    let ``a guest converts as its CoreLib's architecture says``
        (platform : SimulatedUnixPlatform)
        (target : JitTarget)
        : unit
        =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        let ruleFor = NativeFloatConversion.ofJit (FrameworkUnderTest.runtime ()) target

        let name = "ConvertToIntegerNative.cs"
        let image = Roslyn.compile [ guest ruleFor ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        BoundedRun.run
            loggerFactory
            name
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                    }
            }
        |> ExpectRun.ended
        |> expectAllChecksPassed

    /// Conversions that tell the rules apart, each written out by hand from the JIT's import
    /// (`impPrimitiveNamedIntrinsic`) and the definitions of the instructions it emits, rather than
    /// derived as `NativeFloatConversion.ofJit` derives them. The guests above take their
    /// expectations from `ofJit`, and no host runs the real runtime for a foreign target, so these
    /// are what hold `ofJit` to each target and CPU on every host.
    let private independentCases : TestCaseData list =
        let case
            (target : JitTarget)
            (cpu : string)
            (profile : HardwareIntrinsicsProfile)
            (result : PrimitiveInteger)
            (source : float)
            (expected : BigInteger)
            : TestCaseData
            =
            TestCaseData(target, profile, result, source, expected)
                .SetArgDisplayNames (
                    $"%A{target}",
                    cpu,
                    $"%A{result}",
                    source.ToString ("R", CultureInfo.InvariantCulture),
                    expected.ToString CultureInfo.InvariantCulture
                )

        let scalar = HardwareIntrinsicsProfile.ScalarOnly
        let nan = Double.NaN

        [
            // x64 without AVX-512: cvttsd2si for signed and small results; the saturating cast for
            // unsigned 32- and 64-bit ones.
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Int32 nan (BigInteger Int32.MinValue)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Int32 1e10 (BigInteger Int32.MinValue)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Int64 nan (BigInteger Int64.MinValue)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.IntPtr 1e30 (BigInteger Int64.MinValue)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.UInt32 nan BigInteger.Zero
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.UInt32 1e10 (BigInteger UInt32.MaxValue)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.UInt32 (-1.0) BigInteger.Zero
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.UInt64 nan BigInteger.Zero
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.UIntPtr 1e30 (BigInteger UInt64.MaxValue)
            // int.MinValue's low bits are all zero.
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Byte nan BigInteger.Zero
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.SByte 1e10 BigInteger.Zero
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Byte 300.7 (BigInteger 44)
            case JitTarget.X64 "scalar" scalar PrimitiveInteger.Char (-1.0) (BigInteger 65535)
            // x64 with AVX-512: vcvttsd2usi for unsigned 32- and 64-bit results, whose integer
            // indefinite is the maximum.
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.UInt32 nan (BigInteger UInt32.MaxValue)
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.UInt32 (-1.0) (BigInteger UInt32.MaxValue)
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.UInt32 (-0.5) BigInteger.Zero
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.UInt64 nan (BigInteger UInt64.MaxValue)
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.UIntPtr (-1.0) (BigInteger UInt64.MaxValue)
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.Int32 nan (BigInteger Int32.MinValue)
            case JitTarget.X64 "AVX-512" avx512Profile PrimitiveInteger.Byte nan BigInteger.Zero
            // Arm64: the saturating cast, to int first for a small result, whatever the CPU claims.
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Int32 nan BigInteger.Zero
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Int32 1e10 (BigInteger Int32.MaxValue)
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Int64 (-1e30) (BigInteger Int64.MinValue)
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.IntPtr nan BigInteger.Zero
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.UInt32 (-1.0) BigInteger.Zero
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.UInt64 1e30 (BigInteger UInt64.MaxValue)
            // int.MaxValue's low bits are all ones; int.MinValue's are all zero.
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Byte 1e10 (BigInteger 255)
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.SByte 1e10 BigInteger.MinusOne
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Int16 (-1e10) BigInteger.Zero
            case JitTarget.Arm64 "scalar" scalar PrimitiveInteger.Byte 300.7 (BigInteger 44)
            case JitTarget.Arm64 "AVX-512" avx512Profile PrimitiveInteger.UInt32 nan BigInteger.Zero
        ]

    [<TestCaseSource(nameof independentCases)>]
    let ``each target and CPU converts as written out by hand``
        (target : JitTarget)
        (profile : HardwareIntrinsicsProfile)
        (result : PrimitiveInteger)
        (source : float)
        (expected : BigInteger)
        : unit
        =
        for runtime in EmulatedRuntime.supported do
            let rule = NativeFloatConversion.ofJit runtime target profile result
            let bits = FloatToInteger.toIntegerNative rule source

            let actual =
                match result with
                | PrimitiveInteger.UInt64
                | PrimitiveInteger.UIntPtr -> BigInteger (uint64 bits)
                | _ -> BigInteger bits

            if actual <> expected then
                failwith $"%s{FrameworkUnderTest.name runtime}: %A{rule} gave %O{actual}, expected %O{expected}"
