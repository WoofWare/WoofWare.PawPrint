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

    /// A guest that converts each of `guestInputs`, and its narrowing to float32, to every
    /// `PrimitiveInteger`, and returns 0 if every result is what `ruleFor` says, or 1 after naming
    /// the first that is not. The inputs are read from arrays, so no compiler sees a constant
    /// argument to fold.
    let private guest (ruleFor : PrimitiveInteger -> NativeFloatConversion) : string =
        let doubles =
            guestInputs
            |> List.map (fun x -> $"BitConverter.Int64BitsToDouble(%d{BitConverter.DoubleToInt64Bits x}L)")
            |> String.concat ", "

        let singles =
            guestInputs
            |> List.map (fun x -> $"BitConverter.Int32BitsToSingle(%d{BitConverter.SingleToInt32Bits (float32 x)})")
            |> String.concat ", "

        let checksOf (result : PrimitiveInteger) : string =
            let rule = ruleFor result
            let name = csharpName result

            [
                for i, x in List.indexed guestInputs do
                    let expected = literal result (TestFloatToInteger.referenceNative rule x)

                    $"        if (double.ConvertToIntegerNative<%s{name}>(D[%d{i}]) != %s{expected}) return Fail(\"double %s{name} D[%d{i}]\");"

                    let expected =
                        literal result (TestFloatToInteger.referenceNative rule (float (float32 x)))

                    $"        if (float.ConvertToIntegerNative<%s{name}>(F[%d{i}]) != %s{expected}) return Fail(\"float %s{name} F[%d{i}]\");"
            ]
            |> String.concat "\n"

        let methods =
            PrimitiveInteger.all
            |> List.map (fun result ->
                $"    static int Check%A{result}()\n    {{\n%s{checksOf result}\n        return 0;\n    }}"
            )
            |> String.concat "\n\n"

        let calls =
            PrimitiveInteger.all
            |> List.map (fun result -> $"        if (Check%A{result}() != 0) return 1;")
            |> String.concat "\n"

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
    /// the architecture its CoreLib names and the test host's CPU, which the oracle's process shares.
    /// `PAWPRINT_TEST_RUNTIME` selects the runtime whose JIT this holds to the rule, which the host
    /// properties in `TestFloatToInteger` cannot do because they run on the test host's own.
    [<Test>]
    let ``real dotnet converts as its CoreLib's architecture and the host's CPU say`` () : unit =
        let target =
            match NativeRuntimeMachine.ofCoreLibMachine (coffMachine (FrameworkUnderTest.coreLibPath ())) with
            | Some native -> JitTarget.ofNativeRuntime native
            | None ->
                failwith $"the framework under test's CoreLib %s{FrameworkUnderTest.coreLibPath ()} names no JIT target"

        let ruleFor =
            NativeFloatConversion.ofJit (FrameworkUnderTest.runtime ()) target TestFloatToInteger.hostProfile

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
    /// conversions it gets, on any host. PawPrint's CPU is `HardwareIntrinsicsProfile.ScalarOnly`,
    /// which has no AVX-512.
    [<TestCaseSource(nameof flavours)>]
    let ``a guest converts as its CoreLib's architecture says``
        (platform : SimulatedUnixPlatform)
        (target : JitTarget)
        : unit
        =
        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        let ruleFor =
            NativeFloatConversion.ofJit (FrameworkUnderTest.runtime ()) target HardwareIntrinsicsProfile.ScalarOnly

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
