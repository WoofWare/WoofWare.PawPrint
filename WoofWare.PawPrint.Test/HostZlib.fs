namespace WoofWare.PawPrint.Test

open System.Runtime.InteropServices
open FsUnitTyped

/// The zlib entry points of the framework this test process runs on.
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
