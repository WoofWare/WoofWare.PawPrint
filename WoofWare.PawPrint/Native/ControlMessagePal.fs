namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open WoofWare.PosixKernel

/// A `struct cmsghdr`, which begins each control message of a `struct msghdr`'s
/// control buffer.
type ControlMessageHeader =
    {
        /// `cmsg_len`: how long the message says it is, this header included.
        Length : uint64
        /// `cmsg_level`.
        Level : int
        /// `cmsg_type`.
        Type : int
    }

/// How the shim (`pal_networking.c`) reads the control messages `recvmsg(2)` left
/// in a buffer: the C library's `CMSG_*` macros, and the messages that carry a
/// datagram's packet information.
///
/// The walk is glibc's as the shim was compiled with it, and Darwin's; musl's
/// admits a last message that says it is longer than the buffer, where glibc's
/// does not.
[<RequireQualifiedAccess>]
module ControlMessagePal =

    /// `sizeof(struct cmsghdr)`, which is also how far a message's data is from its
    /// start (`CMSG_DATA`). Linux's `cmsg_len` is a `size_t`, and Darwin's a
    /// `socklen_t`.
    let headerSize (flavour : SimulatedUnixFlavour) : int =
        match flavour with
        | SimulatedUnixFlavour.Linux -> 16
        | SimulatedUnixFlavour.Darwin -> 12

    /// The header that `bytes`, `headerSize` of them, are.
    let parseHeader (flavour : SimulatedUnixFlavour) (bytes : ImmutableArray<byte>) : ControlMessageHeader =
        if bytes.Length <> headerSize flavour then
            failwith
                $"ControlMessagePal.parseHeader: given %d{bytes.Length} bytes, but a %O{flavour} struct cmsghdr is %d{headerSize flavour} (this is an interpreter bug)."

        let int32At (offset : int) : int =
            BinaryPrimitives.ReadInt32LittleEndian (bytes.AsSpan().Slice offset)

        match flavour with
        | SimulatedUnixFlavour.Linux ->
            {
                Length = BinaryPrimitives.ReadUInt64LittleEndian (bytes.AsSpan ())
                Level = int32At 8
                Type = int32At 12
            }
        | SimulatedUnixFlavour.Darwin ->
            {
                Length = uint64 (BinaryPrimitives.ReadUInt32LittleEndian (bytes.AsSpan ()))
                Level = int32At 4
                Type = int32At 8
            }

    /// `CMSG_FIRSTHDR`: the offset of the first message in a control buffer of
    /// `controlLength` bytes, if it is long enough to have one.
    let first (flavour : SimulatedUnixFlavour) (controlLength : uint32) : int option =
        if controlLength >= uint32 (headerSize flavour) then
            Some 0
        else
            None

    /// `CMSG_NXTHDR`: the offset of the message after the one at `offset`, whose
    /// header is `header`, in a control buffer of `controlLength` bytes.
    /// `headerAt` reads the header at an offset, and is asked only for one that
    /// lies within the buffer.
    let next
        (flavour : SimulatedUnixFlavour)
        (controlLength : uint32)
        (headerAt : int -> ControlMessageHeader)
        (offset : int)
        (header : ControlMessageHeader)
        : int option
        =
        let controlLength = uint64 controlLength

        match flavour with
        | SimulatedUnixFlavour.Linux ->
            let aligned (length : uint64) : uint64 =
                // Past this the macro's pointer arithmetic can wrap.
                if length > (1UL <<< 62) then
                    failwith
                        $"ControlMessagePal.next: a control message says it is %d{length} bytes long, and the C's arithmetic on the address of what follows it could overflow, which PawPrint does not model."

                (length + 7UL) &&& ~~~7UL

            if header.Length < uint64 (headerSize flavour) then
                None
            else

            let successor = uint64 offset + aligned header.Length

            if successor + uint64 (headerSize flavour) > controlLength then
                None
            else

            let successor = Checked.int successor

            if uint64 successor + aligned (headerAt successor).Length > controlLength then
                None
            else
                Some successor
        | SimulatedUnixFlavour.Darwin ->
            // The alignment is done in 32 bits.
            let aligned = (uint32 header.Length + 3u) &&& ~~~3u
            let successor = uint64 offset + uint64 aligned

            if successor + uint64 (headerSize flavour) > controlLength then
                None
            elif aligned = 0u then
                failwith
                    $"ControlMessagePal.next: a control message says it is %d{header.Length} bytes long, so by Darwin's CMSG_NXTHDR it follows itself, and the shim's loop never ends."
            else
                Some (Checked.int successor)

    /// The `cmsg_level` and `cmsg_type` of the message that holds a datagram's
    /// `struct in_pktinfo` (`IPPROTO_IP`, `IP_PKTINFO`), or if not `isIPv4` its
    /// `struct in6_pktinfo` (`IPPROTO_IPV6`, `IPV6_PKTINFO`).
    let packetInformation (flavour : SimulatedUnixFlavour) (isIPv4 : bool) : int * int =
        match isIPv4, flavour with
        | true, SimulatedUnixFlavour.Linux -> 0, 8
        | true, SimulatedUnixFlavour.Darwin -> 0, 26
        | false, SimulatedUnixFlavour.Linux -> 41, 50
        | false, SimulatedUnixFlavour.Darwin -> 41, 46
