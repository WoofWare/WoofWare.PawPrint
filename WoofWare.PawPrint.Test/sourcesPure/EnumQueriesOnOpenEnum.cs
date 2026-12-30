using System;

// Queries on an enum nested in a generic type. The enum is itself generic, so reflection
// hands out its definition and open constructions of it, and the names and values are in
// its metadata whatever the arguments.
public class Outer<T>
{
    public enum Kind : short
    {
        None = 0,
        First = 1,
        Last = -1,
    }
}

public class Names<U>
{
    public Outer<U>.Kind OverVariable;
    public Outer<U[]>.Kind OverArray;
}

class Program
{
    static int Check(Type open)
    {
        if (!open.IsEnum || !open.ContainsGenericParameters) return 1;

        string[] names = Enum.GetNames(open);
        if (names.Length != 3 || names[0] != "None" || names[1] != "First" || names[2] != "Last") return 2;

        if (Enum.GetUnderlyingType(open) != typeof(short)) return 3;

        Array values = Enum.GetValuesAsUnderlyingType(open);
        if (values.GetType() != typeof(short[]) || values.Length != 3) return 4;
        if ((short)values.GetValue(2) != -1) return 5;

        if (Enum.GetName(open, (short)1) != "First") return 6;
        if (!Enum.IsDefined(open, (short)-1) || Enum.IsDefined(open, (short)7)) return 7;

        // An array of the enum itself would be an array of an open type.
        try
        {
            Enum.GetValues(open);
            return 8;
        }
        catch (NotSupportedException)
        {
        }

        return 0;
    }

    static int Main(string[] args)
    {
        int result = Check(typeof(Outer<>.Kind));
        if (result != 0) return result;

        result = Check(typeof(Names<>).GetField("OverVariable").FieldType);
        if (result != 0) return 10 + result;

        result = Check(typeof(Names<>).GetField("OverArray").FieldType);
        if (result != 0) return 20 + result;

        if (Enum.GetValues(typeof(Outer<int>.Kind)).Length != 3) return 30;

        // Not enums, and refused before the runtime is asked.
        try
        {
            Enum.GetNames(typeof(Outer<>));
            return 31;
        }
        catch (ArgumentException)
        {
        }

        return 0;
    }
}
