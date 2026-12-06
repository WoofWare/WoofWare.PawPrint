using System;
using System.Collections;
using System.Runtime.Serialization;

#pragma warning disable SYSLIB0050, SYSLIB0051

public class Program
{
    // `Exception`'s serialization constructor stores a trace string in `_stackTraceString`, and
    // `Exception.StackTrace` answers that string in preference to rendering the trace the exception
    // was thrown with. Throwing the exception clears it: CoreCLR's `IL_Throw` nulls `_stackTrace`
    // and `_stackTraceString` (`ClearStackTracePreservingRemoteStackTrace`), and every frame
    // `StackTraceInfo::AppendElement` records nulls `_stackTraceString` again. The remote trace
    // string survives, at the head of the rendered trace.
    //
    // Returns 0 on success, or the number of the first check that failed.

    class Deserialized : Exception
    {
        public Deserialized(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }

    // Every value below is read back as the type it was stored with, so `SerializationInfo` never
    // converts and never consults this.
    class NoConversions : IFormatterConverter
    {
        public object Convert(object value, Type type) => throw new InvalidOperationException();
        public object Convert(object value, TypeCode typeCode) => throw new InvalidOperationException();
        public bool ToBoolean(object value) => throw new InvalidOperationException();
        public byte ToByte(object value) => throw new InvalidOperationException();
        public char ToChar(object value) => throw new InvalidOperationException();
        public DateTime ToDateTime(object value) => throw new InvalidOperationException();
        public decimal ToDecimal(object value) => throw new InvalidOperationException();
        public double ToDouble(object value) => throw new InvalidOperationException();
        public short ToInt16(object value) => throw new InvalidOperationException();
        public int ToInt32(object value) => throw new InvalidOperationException();
        public long ToInt64(object value) => throw new InvalidOperationException();
        public sbyte ToSByte(object value) => throw new InvalidOperationException();
        public float ToSingle(object value) => throw new InvalidOperationException();
        public string ToString(object value) => throw new InvalidOperationException();
        public ushort ToUInt16(object value) => throw new InvalidOperationException();
        public uint ToUInt32(object value) => throw new InvalidOperationException();
        public ulong ToUInt64(object value) => throw new InvalidOperationException();
    }

    const string SerializedTrace = "   at Serialized.Frame()";

    static Deserialized Make(string remoteTrace)
    {
        var info = new SerializationInfo(typeof(Deserialized), new NoConversions());
        info.AddValue("Message", "deserialized", typeof(string));
        info.AddValue("Data", null, typeof(IDictionary));
        info.AddValue("InnerException", null, typeof(Exception));
        info.AddValue("HelpURL", null, typeof(string));
        info.AddValue("StackTraceString", SerializedTrace, typeof(string));
        info.AddValue("RemoteStackTraceString", remoteTrace, typeof(string));
        info.AddValue("HResult", 17);
        info.AddValue("Source", null, typeof(string));
        return new Deserialized(info, new StreamingContext(StreamingContextStates.All));
    }

    static void Thrower(Exception e)
    {
        throw e;
    }

    static string ThrowAndRead(Exception e)
    {
        try
        {
            Thrower(e);
            return null;
        }
        catch (Deserialized caught)
        {
            return caught.StackTrace;
        }
    }

    public static int Main(string[] args)
    {
        Deserialized plain = Make(null);
        if (plain.StackTrace != SerializedTrace) return 1;

        string thrown = ThrowAndRead(plain);
        if (thrown == null) return 2;
        if (thrown.Contains("Serialized.Frame")) return 3;
        if (!thrown.Contains("Program.Thrower(Exception e)")) return 4;
        if (!thrown.Contains("Program.ThrowAndRead(Exception e)")) return 5;

        const string remote = "   at Remote.Frame()\n--- remote boundary ---\n";
        Deserialized withRemote = Make(remote);
        if (withRemote.StackTrace != remote + SerializedTrace) return 6;

        string thrownWithRemote = ThrowAndRead(withRemote);
        if (thrownWithRemote == null) return 7;
        if (!thrownWithRemote.StartsWith(remote, StringComparison.Ordinal)) return 8;
        if (thrownWithRemote.Contains("Serialized.Frame")) return 9;
        if (!thrownWithRemote.Contains("Program.Thrower(Exception e)")) return 10;

        return 0;
    }
}
