namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Runtime.InteropServices
open FsUnitTyped
open WoofWare.PawPrint

/// The zlib entry points of the framework this test process runs on, and of .NET 11's.
[<RequireQualifiedAccess>]
module internal HostZlib =
    /// `PAL_ZStream`.
    [<Struct ; StructLayout(LayoutKind.Sequential)>]
    type ZStream =
        val mutable NextIn : nativeint
        val mutable NextOut : nativeint
        val mutable Msg : nativeint
        val mutable InternalState : nativeint
        val mutable AvailIn : uint32
        val mutable AvailOut : uint32

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_DeflateInit2_")>]
    extern int deflateInit2(ZStream& stream, int level, int method, int windowBits, int memLevel, int strategy)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Deflate")>]
    extern int deflate(ZStream& stream, int flush)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_DeflateEnd")>]
    extern int deflateEnd(ZStream& stream)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateInit2_")>]
    extern int inflateInit2(ZStream& stream, int windowBits)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Inflate")>]
    extern int inflate(ZStream& stream, int flush)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateReset2_")>]
    extern int inflateReset2(ZStream& stream, int windowBits)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateEnd")>]
    extern int inflateEnd(ZStream& stream)

    type DeflateInit = delegate of byref<ZStream> * int * int * int * int * int -> int
    type DeflateFlushing = delegate of byref<ZStream> * int -> int
    type DeflateWhole = delegate of byref<ZStream> -> int

    /// The compressor of one framework.
    type Compressor =
        {
            Init : DeflateInit
            Deflate : DeflateFlushing
            /// Fails on a framework that does not export it.
            Reset : DeflateWhole
            End : DeflateWhole
        }

    /// The compressor of the framework this test process runs on, which is .NET 10's and so cannot be reset.
    let compressor : Compressor =
        {
            Init =
                DeflateInit (fun stream level method windowBits memLevel strategy ->
                    deflateInit2 (&stream, level, method, windowBits, memLevel, strategy)
                )
            Deflate = DeflateFlushing (fun stream flush -> deflate (&stream, flush))
            Reset = DeflateWhole (fun _ -> failwith "this framework's zlib has no CompressionNative_DeflateReset")
            End = DeflateWhole (fun stream -> deflateEnd &stream)
        }

    /// The compressor of .NET 11.
    let net11Compressor : Lazy<Compressor> =
        lazy
            let directory =
                FrameworkUnderTest.requireSharedFrameworkDirectoryOf EmulatedRuntime.Net11

            let extension = if OperatingSystem.IsMacOS () then "dylib" else "so"

            let library =
                NativeLibrary.Load (Path.Combine (directory, $"libSystem.IO.Compression.Native.%s{extension}"))

            let export (name : string) : nativeint = NativeLibrary.GetExport (library, name)

            {
                Init =
                    export "CompressionNative_DeflateInit2_"
                    |> Marshal.GetDelegateForFunctionPointer<DeflateInit>
                Deflate =
                    export "CompressionNative_Deflate"
                    |> Marshal.GetDelegateForFunctionPointer<DeflateFlushing>
                Reset =
                    export "CompressionNative_DeflateReset"
                    |> Marshal.GetDelegateForFunctionPointer<DeflateWhole>
                End =
                    export "CompressionNative_DeflateEnd"
                    |> Marshal.GetDelegateForFunctionPointer<DeflateWhole>
            }

    /// What both frameworks have.
    let version : ZlibVersion = ZlibVersion.ZlibNg_2_2_5

    /// The window of `1 <<< exponent` bytes.
    let window (exponent : int) : WindowBits =
        WindowBits.tryCreate exponent |> Option.get

    /// The `windowBits` that has `inflateInit2` read `format`.
    let inflateWindowBits (format : InflateFormat) : int =
        let exponentOrZero (window : WindowBits option) : int =
            window |> Option.map WindowBits.exponent |> Option.defaultValue 0

        match format with
        | InflateFormat.Raw window -> -(WindowBits.exponent window)
        | InflateFormat.Zlib window -> exponentOrZero window
        | InflateFormat.Gzip window -> WindowBits.exponent window + 16
        | InflateFormat.ZlibOrGzip window -> exponentOrZero window + 32

    /// The `windowBits` that has `deflateInit2` write `format` with `window`.
    let deflateWindowBits (format : DeflateFormat) (window : WindowBits) : int =
        match format with
        | DeflateFormat.Raw -> -(WindowBits.exponent window)
        | DeflateFormat.Zlib -> WindowBits.exponent window
        | DeflateFormat.Gzip -> WindowBits.exponent window + 16

    /// `deflateInit2`'s number for `strategy`.
    let strategyNumber (strategy : DeflateStrategy) : int =
        match strategy with
        | DeflateStrategy.Default -> 0
        | DeflateStrategy.Filtered -> 1
        | DeflateStrategy.HuffmanOnly -> 2
        | DeflateStrategy.RunLength -> 3
        | DeflateStrategy.Fixed -> 4

    /// `data` compressed whole.
    let compress (level : int) (windowBits : int) (memLevel : int) (strategy : int) (data : byte[]) : byte[] =
        let mutable stream = ZStream ()

        deflateInit2 (&stream, level, 8, windowBits, memLevel, strategy)
        |> shouldEqual 0

        try
            let output = Array.zeroCreate<byte> (data.Length * 2 + 1000)
            let input = GCHandle.Alloc (data, GCHandleType.Pinned)
            let pinned = GCHandle.Alloc (output, GCHandleType.Pinned)

            try
                stream.NextIn <- input.AddrOfPinnedObject ()
                stream.AvailIn <- uint32<int> data.Length
                stream.NextOut <- pinned.AddrOfPinnedObject ()
                stream.AvailOut <- uint32<int> output.Length
                deflate (&stream, 4) |> shouldEqual 1
                output.[.. output.Length - int<uint32> stream.AvailOut - 1]
            finally
                input.Free ()
                pinned.Free ()
        finally
            deflateEnd &stream |> ignore<int>
