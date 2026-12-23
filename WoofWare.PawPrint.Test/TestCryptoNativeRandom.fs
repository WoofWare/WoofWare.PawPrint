namespace WoofWare.PawPrint.Test

open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// `CryptoNative_GetRandomBytes`, which `RandomNumberGenerator` reaches on the linux-x64 CoreLib
/// (`RandomNumberGeneratorImplementation.GetBytes` through `Interop.Crypto.GetRandomBytes`), and
/// the `getrandom(2)` loop that answers it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCryptoNativeRandom =

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 200

    let private seededKernel (seed : uint64) : EmulatedKernel =
        EmulatedKernel.initialImage
        |> KernelImage.mapMachine (UnixBootImage.withEntropySeed seed)
        |> EmulatedKernel.boot

    /// The flags do not choose a different pool: OpenSSL's `getrandom(..., 0)` and CoreCLR's
    /// `getrandom(..., GRND_INSECURE)` draw the same bytes from one stream, and leave it in the
    /// same place.
    [<Test>]
    let ``getrandom draws the pool's stream whatever the flags`` () : unit =
        let property (seed : uint64) (count : byte) : bool =
            let blocking, afterBlocking =
                LinuxGetRandom.fill "test" (ThreadId 0) (int count) 0u (seededKernel seed)

            let insecure, afterInsecure =
                LinuxGetRandom.fill "test" (ThreadId 0) (int count) GetRandomFlags.Insecure (seededKernel seed)

            let expected, _ = NonCryptoRandom.drawBytes (int count) seed

            Seq.toArray blocking = expected
            && Seq.toArray insecure = expected
            && UnixSystem.entropyPool afterBlocking.System = UnixSystem.entropyPool afterInsecure.System

        Check.One (propertyConfig, property)

    [<Test>]
    let ``getrandom is refused under a Darwin kernel`` () : unit =
        let kernel =
            EmulatedKernel.create SimulatedUnixPlatform.macOsArm64 StandardStreamsConfig.piped

        let exn =
            Assert.Catch (fun () ->
                LinuxGetRandom.fill "probe" (ThreadId 0) 16 0u kernel
                |> ignore<System.Collections.Immutable.ImmutableArray<byte> * EmulatedKernel>
            )

        exn.Message |> shouldContainText "probe"
        exn.Message |> shouldContainText "Linux KernelConfig.UnixPlatform"

    /// A count no host array can hold is refused by name, before anything is drawn, rather than
    /// dying of the host's `OutOfMemoryException`: a guest may own that much native memory.
    [<Test>]
    let ``getrandom of more bytes than a host array holds is refused`` () : unit =
        let exn =
            Assert.Catch (fun () ->
                LinuxGetRandom.fill "probe" (ThreadId 0) (System.Array.MaxLength + 1) 0u (seededKernel 0UL)
                |> ignore<System.Collections.Immutable.ImmutableArray<byte> * EmulatedKernel>
            )

        (exn :? System.OutOfMemoryException) |> shouldEqual false
        exn.Message |> shouldContainText "probe"
        exn.Message |> shouldContainText (string (System.Array.MaxLength + 1))

    [<Test>]
    let ``RandomNumberGenerator.GetInt32 runs on the linux-x64 CoreLib`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let source =
            """
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args)
    {
        int value = RandomNumberGenerator.GetInt32(1, 100);
        return value >= 1 && value < 100 ? 0 : 1;
    }
}
"""

        let terminalState =
            runOnLinuxFramework "CryptoNativeGetInt32.cs" frameworkDir source

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

    /// Each `RAND_bytes` is one `getrandom` of its own, so each of three fills is a run of the
    /// kernel's pool, later in it than the one before, wherever in it the runtime's start-up has
    /// left off.
    [<Test>]
    let ``RandomNumberGenerator's bytes are successive draws from the kernel's pool`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let source =
            """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    // Raw write(2) rather than Console, which might draw from the pool itself.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    public static unsafe int Main(string[] args)
    {
        byte[] all = new byte[192];
        RandomNumberGenerator.Fill(new Span<byte>(all, 0, 64));
        RandomNumberGenerator.Fill(new Span<byte>(all, 64, 64));
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(all, 128, 64);
        }

        fixed (byte* p = all)
        {
            return Write((IntPtr)1, p, all.Length) == all.Length ? 0 : 1;
        }
    }
}
"""

        let terminalState =
            runOnLinuxFramework "CryptoNativePoolWindow.cs" frameworkDir source

        terminalState.LatchedExitCode |> shouldEqual 0

        let stdout =
            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
            |> Seq.toArray

        stdout.Length |> shouldEqual 192

        let stream, _ = NonCryptoRandom.drawBytes (1 <<< 16) UnixSystem.defaultEntropySeed

        let offsetsOf (fill : byte[]) : int list =
            [ 0 .. stream.Length - fill.Length ]
            |> List.filter (fun offset -> stream.[offset .. offset + fill.Length - 1] = fill)

        let offsets =
            stdout
            |> Array.chunkBySize 64
            |> Array.map (fun fill ->
                match offsetsOf fill with
                | [ offset ] -> offset
                | other ->
                    failwith $"A 64-byte fill is at %A{other} in the pool's first 64 KiB, not at exactly one place."
            )

        offsets.[0] |> shouldBeSmallerThan offsets.[1]
        offsets.[1] |> shouldBeSmallerThan offsets.[2]

    /// OpenSSL keeps no descriptor a guest can reach, so closing the one System.Native's minipal
    /// holds breaks `Guid.NewGuid`'s path and leaves `RandomNumberGenerator` working.
    [<Test>]
    let ``RandomNumberGenerator survives the guest closing minipal's descriptor`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let source =
            """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Open", SetLastError = true)]
    static extern unsafe IntPtr Open(byte* path, int flags, int mode);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Close", SetLastError = true)]
    static extern int Close(IntPtr fd);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetCryptographicallySecureRandomBytes")]
    static extern unsafe int GetCryptographicallySecureRandomBytes(byte* buffer, int length);

    static unsafe IntPtr OpenDevNull()
    {
        byte[] path = System.Text.Encoding.ASCII.GetBytes("/dev/null\0");
        fixed (byte* p = path) return Open(p, 0, 0);
    }

    static unsafe int Secure(byte[] buffer)
    {
        fixed (byte* p = buffer) return GetCryptographicallySecureRandomBytes(p, buffer.Length);
    }

    public static int Main(string[] args)
    {
        IntPtr lowest = OpenDevNull();
        if (lowest == (IntPtr)(-1)) return 1;
        if (Close(lowest) != 0) return 2;

        // minipal opens its descriptor at its first secure call, at the lowest free number.
        byte[] buffer = new byte[16];
        if (Secure(buffer) != 0) return 3;
        if (Close(lowest) != 0) return 4;
        if (Secure(buffer) != -1) return 5;

        byte[] random = new byte[32];
        RandomNumberGenerator.Fill(random);
        foreach (byte b in random)
        {
            if (b != 0) return 0;
        }
        return 6;
    }
}
"""

        let terminalState =
            runOnLinuxFramework "CryptoNativeAfterMinipalClosed.cs" frameworkDir source

        terminalState.LatchedExitCode |> shouldEqual 0

    let private handRolled (num : string) (buffer : string) : string =
        $"""
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{{
    [DllImport("libSystem.Security.Cryptography.Native.OpenSsl", EntryPoint = "CryptoNative_EnsureOpenSslInitialized")]
    static extern int EnsureOpenSslInitialized();

    [DllImport("libSystem.Security.Cryptography.Native.OpenSsl", EntryPoint = "CryptoNative_GetRandomBytes")]
    static extern int GetRandomBytes(byte* buf, int num);

    public static int Main(string[] args)
    {{
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte* storage = stackalloc byte[16];
        return GetRandomBytes(%s{buffer}, %s{num});
    }}
}}
"""

    /// CoreLib asks only for a non-empty span, so a count that is not positive or a null buffer
    /// is a hand-rolled P/Invoke, whose answer would depend on the OpenSSL the shim links. A count
    /// longer than the buffer is refused before anything is drawn, however large it is.
    [<TestCase("0", "storage", "num is 0")>]
    [<TestCase("-1", "storage", "num is -1")>]
    [<TestCase("16", "null", "buf")>]
    [<TestCase("int.MaxValue", "storage", "leaves the storage the buffer names")>]
    let ``a hand-rolled call outside CoreLib's envelope is refused``
        (num : string, buffer : string, expected : string)
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let exn =
            Assert.Catch (fun () ->
                runOnLinuxFramework "CryptoNativeHandRolled.cs" frameworkDir (handRolled num buffer)
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_GetRandomBytes"
        exn.Message |> shouldContainText expected

    [<Test>]
    let ``a hand-rolled call within CoreLib's envelope answers 1`` () : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework "CryptoNativeHandRolledOk.cs" frameworkDir (handRolled "16" "storage")

        terminalState.LatchedExitCode |> shouldEqual 1
