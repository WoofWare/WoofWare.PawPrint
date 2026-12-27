using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

// `SystemNative_TryGetIPPacketInformation`, given control buffers made up here:
// which message it finds, by the C library's rules for walking them, and what it
// stores. Where a rule differs between Linux and Darwin, so does the check.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
unsafe class Program
{
    // `pal_networking.h`'s.
    struct MessageHeader
    {
        public byte* SocketAddress;
        public void* IOVectors;
        public byte* ControlBuffer;
        public int SocketAddressLen;
        public int IOVectorCount;
        public int ControlBufferLen;
        public int Flags;
    }

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_TryGetIPPacketInformation")]
    static extern int TryGetIPPacketInformation(MessageHeader* messageHeader, int isIPv4, byte* packetInfo);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetErrNo")]
    static extern int GetErrNo();

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_SetErrNo")]
    static extern void SetErrNo(int error);

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    // `sizeof(struct cmsghdr)`, and what each message is padded to.
    static readonly int Header = Darwin ? 12 : 16;
    static readonly int Alignment = Darwin ? 4 : 8;

    static readonly int PacketInfo4 = Darwin ? 26 : 8;
    static readonly int PacketInfo6 = Darwin ? 46 : 50;

    // A control message that says it is `length` bytes long, padded.
    static byte[] Message(long length, int level, int type, byte[] data)
    {
        var bytes = new byte[(Header + data.Length + Alignment - 1) / Alignment * Alignment];
        if (Darwin) BitConverter.GetBytes((uint)length).CopyTo(bytes, 0);
        else BitConverter.GetBytes(length).CopyTo(bytes, 0);
        BitConverter.GetBytes(level).CopyTo(bytes, Header - 8);
        BitConverter.GetBytes(type).CopyTo(bytes, Header - 4);
        data.CopyTo(bytes, Header);
        return bytes;
    }

    // Interface 7, address 1.2.3.4 of its own, sent to 10.20.30.`last`.
    static byte[] V4(byte last, int length = 12, int level = 0) =>
        Message(Header + length, level, PacketInfo4, new byte[] { 7, 0, 0, 0, 1, 2, 3, 4, 10, 20, 30, last });

    // Sent to 102:304:...:f10, by interface 9.
    static byte[] V6(int length = 20) =>
        Message(Header + length, 41, PacketInfo6, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 9, 0, 0, 0 });

    static byte[] Other(int length = 4) => Message(Header + length, 1, 1, new byte[] { 1, 2, 3, 4 });

    static byte[] Concat(params byte[][] messages) => messages.SelectMany(m => m).ToArray();

    // Ask about `length` bytes of `buffer`, and check that what is stored is
    // `expected`, or nothing if that is null.
    static bool Finds(byte[]? expected, byte[] buffer, int length, bool isIPv4 = true, int vectors = 0)
    {
        // Room past the buffer, as a message may say it is longer.
        var room = new byte[buffer.Length + 16];
        buffer.CopyTo(room, 0);
        var information = new byte[40];
        Array.Fill(information, (byte)0xAA);
        int found;
        fixed (byte* control = room)
        fixed (byte* stored = information)
        {
            var header = new MessageHeader { ControlBuffer = control, ControlBufferLen = length, IOVectorCount = vectors };
            found = TryGetIPPacketInformation(&header, isIPv4 ? 1 : 0, stored);
        }

        if (found != (expected is null ? 0 : 1)) return false;
        var whole = new byte[40];
        Array.Fill(whole, (byte)0xAA);
        if (expected is not null)
        {
            // The address, then `IsIPv6` for one that is, then the interface.
            expected.AsSpan(0, expected.Length - 4).CopyTo(whole);
            if (!isIPv4) new byte[] { 1, 0, 0, 0 }.CopyTo(whole, 16);
            expected.AsSpan(expected.Length - 4).CopyTo(whole.AsSpan(24));
        }

        return information.AsSpan().SequenceEqual(whole);
    }

    static bool Finds(byte[]? expected, byte[] buffer, bool isIPv4 = true) => Finds(expected, buffer, buffer.Length, isIPv4);

    static byte[] Found4(byte last) => new byte[] { 10, 20, 30, last, 7, 0, 0, 0 };

    static readonly byte[] Found6 = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 9, 0, 0, 0 };

    static int Nulls()
    {
        byte information;
        MessageHeader header = default;
        if (TryGetIPPacketInformation(null, 1, &information) != 0) return 1;
        if (TryGetIPPacketInformation(&header, 1, null) != 0) return 2;
        if (TryGetIPPacketInformation(&header, 1, &information) != 0) return 3;
        header.ControlBufferLen = 100;
        if (TryGetIPPacketInformation(&header, 1, &information) != 0) return 4;
        return 0;
    }

    static int One()
    {
        if (!Finds(Found4(1), V4(1))) return 10;
        if (!Finds(null, V4(1), isIPv4: false)) return 11;
        if (!Finds(Found6, V6(), isIPv4: false)) return 12;
        if (!Finds(null, V6())) return 13;
        if (!Finds(null, V4(1, level: 1))) return 14;

        // The buffer need hold only the header.
        if (!Finds(null, V4(1), Header - 1)) return 15;
        if (!Finds(Found4(1), V4(1), Header)) return 16;
        if (!Finds(null, V4(1), 0)) return 17;

        // The length a message gives counts its header, but is compared with the
        // size of the data alone.
        foreach (int length in new[] { 0, 1, 11, 12, 1000 })
            if (!Finds(length < 12 ? null : Found4(1), V4(1, length - Header))) return 18;
        foreach (int length in new[] { 0, 1, 19, 20, 1000 })
            if (!Finds(length < 20 ? null : Found6, V6(length - Header), isIPv4: false)) return 19;
        return 0;
    }

    static int Several()
    {
        if (!Finds(Found4(1), Concat(V4(1), V4(2)))) return 30;
        if (!Finds(Found4(1), Concat(V6(), V4(1)))) return 31;
        if (!Finds(Found6, Concat(V4(1), Other(), V6()), isIPv4: false)) return 32;

        // The second message is found by the length the first gives, padded, which
        // must be more than its header's.
        foreach (int length in new[] { -Header, 1 - Header, -1, 0, 1, Alignment, Alignment + 1, 1000 })
        {
            // The first message's data is 4 bytes, and its padding.
            bool reached = length > 0 && length <= Other().Length - Header;
            if (!Finds(reached ? Found4(1) : null, Concat(Other(length), V4(1)))) return 33;
        }

        // The second must have its header within the buffer. If it has, but says it
        // runs past the end, then on Linux the answer depends on the C library the
        // shim was built with, so is not asked for.
        byte[] two = Concat(Other(), V4(1));
        int data = V4(1).Length - Header;
        for (int cut = 0; cut <= two.Length; cut++)
            if ((Darwin || cut == 0 || cut > data) && !Finds(cut <= data ? Found4(1) : null, two, two.Length - cut)) return 34;
        foreach (int length in new[] { 0, 11, 12, Header + 12, Header + data, Header + data + 1, 1000 })
            if ((Darwin || length <= Header + data) && !Finds(length >= 12 ? Found4(1) : null, Concat(Other(), V4(1, length - Header)))) return 35;

        // A message of no length ends the walk.
        if (!Finds(null, Concat(Other(), Other(-Header), V4(1)))) return 36;

        // Linux's walk ends too at one that says it is shorter than a header, where
        // Darwin's pads that length to a header's and goes on to the data.
        if (!Finds(Darwin ? Found4(1) : null, Message(Header - 1, 1, 1, V4(1)))) return 37;
        return 0;
    }

    static int Overlaps()
    {
        // What is stored may land on the message it is read from: the address is
        // stored before the interface is read.
        var room = new byte[Header + 40];
        V4(1).CopyTo(room, 0);
        fixed (byte* control = room)
        {
            var header = new MessageHeader { ControlBuffer = control, ControlBufferLen = Header + 12 };
            if (TryGetIPPacketInformation(&header, 1, control + Header) != 1) return 40;
        }

        if (!room.AsSpan(Header, 4).SequenceEqual(new byte[] { 10, 20, 30, 1 })) return 41;
        if (!room.AsSpan(Header + 24, 4).SequenceEqual(new byte[] { 10, 20, 30, 1 })) return 42;

        // And so is `IsIPv6`, which lands on the interface.
        room = new byte[Header + 40];
        V6().CopyTo(room, 0);
        fixed (byte* control = room)
        {
            var header = new MessageHeader { ControlBuffer = control, ControlBufferLen = Header + 20 };
            if (TryGetIPPacketInformation(&header, 0, control + Header) != 1) return 43;
        }

        if (!room.AsSpan(Header + 24, 4).SequenceEqual(new byte[] { 1, 0, 0, 0 })) return 44;
        return 0;
    }

    static int Extremes()
    {
        // Only a message's length is read if that ends the walk, so no more of it
        // need exist.
        var length = new byte[Darwin ? 4 : 8];
        byte information;
        fixed (byte* control = length)
        {
            var header = new MessageHeader { ControlBuffer = control, ControlBufferLen = Header };
            if (TryGetIPPacketInformation(&header, 1, &information) != 0) return 45;
        }

        // The longest that a Darwin message can say it is: padding it does not wrap
        // round to nothing.
        if (Darwin)
            foreach (long most in new[] { 0xFFFFFFFCL, 0xFFFFFFFDL, 0xFFFFFFFFL })
                if (!Finds(null, Concat(Message(most, 1, 1, new byte[4]), V4(1)))) return 46;
        return 0;
    }

    static int Errors()
    {
        // More iovecs than IOV_MAX have the shim ask what kind of socket -1 is.
        const int EBADF = 9;
        SetErrNo(1);
        if (!Finds(Found4(1), V4(1), V4(1).Length, vectors: 1024)) return 50;
        if (GetErrNo() != 1) return 51;
        if (!Finds(Found4(1), V4(1), V4(1).Length, vectors: 1025)) return 52;
        return GetErrNo() == EBADF ? 0 : 53;
    }

    static int Main()
    {
        int result = Nulls();
        if (result == 0) result = One();
        if (result == 0) result = Several();
        if (result == 0) result = Overlaps();
        if (result == 0) result = Extremes();
        if (result == 0) result = Errors();
        return result;
    }
}
