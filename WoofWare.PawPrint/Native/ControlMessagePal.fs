namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open WoofWare.PosixKernel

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

    /// How many bytes of a header are its `cmsg_len`, which it begins with.
    let lengthSize (flavour : SimulatedUnixFlavour) : int =
        match flavour with
        | SimulatedUnixFlavour.Linux -> 8
        | SimulatedUnixFlavour.Darwin -> 4

    /// How far into a header its `cmsg_level` is, an `int`.
    let levelOffset (flavour : SimulatedUnixFlavour) : int = lengthSize flavour

    /// How far into a header its `cmsg_type` is, an `int`.
    let typeOffset (flavour : SimulatedUnixFlavour) : int = lengthSize flavour + 4

    /// The `cmsg_len`, how long a message says it is with its header, that `bytes`,
    /// `lengthSize` of them, are.
    let parseLength (flavour : SimulatedUnixFlavour) (bytes : ImmutableArray<byte>) : uint64 =
        match flavour with
        | SimulatedUnixFlavour.Linux -> BinaryPrimitives.ReadUInt64LittleEndian (bytes.AsSpan ())
        | SimulatedUnixFlavour.Darwin -> uint64 (BinaryPrimitives.ReadUInt32LittleEndian (bytes.AsSpan ()))

    /// `CMSG_FIRSTHDR`: the offset of the first message in a control buffer of
    /// `controlLength` bytes, if it is long enough to have one.
    let first (flavour : SimulatedUnixFlavour) (controlLength : uint32) : int option =
        if controlLength >= uint32 (headerSize flavour) then
            Some 0
        else
            None

    /// The furthest into a control buffer that `next` finds a message: its header,
    /// and the packet information after it, then lie at offsets an `int` holds.
    let furthest (flavour : SimulatedUnixFlavour) : int =
        Int32.MaxValue
        - headerSize flavour
        - SimulatedUnixPlatform.internetV6PacketInformationSize

    /// `offset`, which follows a message that says it is `length` bytes long, if it
    /// is no further than `furthest`.
    let private representable (flavour : SimulatedUnixFlavour) (length : uint64) (offset : uint64) : int =
        if offset > uint64 (furthest flavour) then
            failwith
                $"ControlMessagePal.next: a control message says it is %d{length} bytes long, which puts the next at %d{offset} bytes into the control buffer, and PawPrint reads none further than %d{furthest flavour} bytes into it."

        int offset

    /// `CMSG_NXTHDR`: the offset of the message after the one at `offset`, which
    /// says it is `length` bytes long and not 0, in a control buffer of
    /// `controlLength` bytes. `lengthAt` reads the `cmsg_len` at an offset, and is
    /// asked only for that of a header that lies within the buffer.
    let next
        (flavour : SimulatedUnixFlavour)
        (controlLength : uint32)
        (lengthAt : int -> uint64)
        (offset : int)
        (length : uint64)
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

            if length < uint64 (headerSize flavour) then
                None
            else

            let successor = uint64 offset + aligned length

            if successor + uint64 (headerSize flavour) > controlLength then
                None
            else

            let successor = representable flavour length successor

            if uint64 successor + aligned (lengthAt successor) > controlLength then
                None
            else
                Some successor
        | SimulatedUnixFlavour.Darwin ->
            // The padding is added in 64 bits, though `cmsg_len` has 32.
            let successor = uint64 offset + ((length + 3UL) &&& ~~~3UL)

            if successor + uint64 (headerSize flavour) > controlLength then
                None
            else
                Some (representable flavour length successor)

    /// The `cmsg_level` and `cmsg_type` of the message that holds a datagram's
    /// `struct in_pktinfo` (`IPPROTO_IP`, `IP_PKTINFO`), or if not `isIPv4` its
    /// `struct in6_pktinfo` (`IPPROTO_IPV6`, `IPV6_PKTINFO`).
    let packetInformation (flavour : SimulatedUnixFlavour) (isIPv4 : bool) : int * int =
        match isIPv4, flavour with
        | true, SimulatedUnixFlavour.Linux -> 0, 8
        | true, SimulatedUnixFlavour.Darwin -> 0, 26
        | false, SimulatedUnixFlavour.Linux -> 41, 50
        | false, SimulatedUnixFlavour.Darwin -> 41, 46
