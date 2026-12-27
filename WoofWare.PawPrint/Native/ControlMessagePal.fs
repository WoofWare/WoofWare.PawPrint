namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open WoofWare.PosixKernel

/// How the shim (`pal_networking.c`) reads the control messages `recvmsg(2)` left
/// in a buffer: the C library's `CMSG_*` macros, and the messages that carry a
/// datagram's packet information.
///
/// The macros are compiled into the shim, so on Linux the walk is that of the C
/// library it was built with. Builds disagree about whether to visit a message
/// at the end of the buffer, or that says it runs past it: `isDisputed` says which
/// those are.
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
    /// `controlLength` bytes. Its header lies within the buffer, though it may be
    /// one that not every build of the shim visits (`isDisputed`).
    let next (flavour : SimulatedUnixFlavour) (controlLength : uint32) (offset : int) (length : uint64) : int option =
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
                Some (representable flavour length successor)
        | SimulatedUnixFlavour.Darwin ->
            // The padding is added in 64 bits, though `cmsg_len` has 32.
            let successor = uint64 offset + ((length + 3UL) &&& ~~~3UL)

            if successor + uint64 (headerSize flavour) > controlLength then
                None
            else
                Some (representable flavour length successor)

    /// Whether builds of the flavour's shim disagree about visiting the message at
    /// `offset`, which says it is `length` bytes long, in a control buffer of
    /// `controlLength` bytes. One that does not visit it ends the walk there, and so
    /// would one that does if it is not the message sought.
    let isDisputed (flavour : SimulatedUnixFlavour) (controlLength : uint32) (offset : int) (length : uint64) : bool =
        match flavour with
        | SimulatedUnixFlavour.Darwin -> false
        | SimulatedUnixFlavour.Linux ->
            // Measured: Microsoft's build, from an older glibc, does not visit a
            // message whose padded length runs past the end, unless it is the
            // first; one built with glibc 2.44 does; and one built with musl does
            // too, but does not visit one of any length whose header the buffer
            // ends with.
            let room = uint64 controlLength - uint64 offset

            offset > 0
            && (room <= uint64 (headerSize flavour)
                || length > room
                || ((length + 7UL) &&& ~~~7UL) > room)

    /// The `cmsg_level` and `cmsg_type` of the message that holds a datagram's
    /// `struct in_pktinfo` (`IPPROTO_IP`, `IP_PKTINFO`), or if not `isIPv4` its
    /// `struct in6_pktinfo` (`IPPROTO_IPV6`, `IPV6_PKTINFO`).
    let packetInformation (flavour : SimulatedUnixFlavour) (isIPv4 : bool) : int * int =
        match isIPv4, flavour with
        | true, SimulatedUnixFlavour.Linux -> 0, 8
        | true, SimulatedUnixFlavour.Darwin -> 0, 26
        | false, SimulatedUnixFlavour.Linux -> 41, 50
        | false, SimulatedUnixFlavour.Darwin -> 41, 46
