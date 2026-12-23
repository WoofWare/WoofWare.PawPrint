using System.IO;
using System.Xml.Serialization;

// `XmlSerializer` over a plain class. It first asks for a pregenerated `*.XmlSerializers` assembly,
// which does not exist, and then generates or interprets a serializer of its own.
public class Point
{
    public int X;
    public string Label;
}

public class Program
{
    public static int Main (string[] args)
    {
        var serializer = new XmlSerializer (typeof (Point));

        var writer = new StringWriter ();
        serializer.Serialize (writer, new Point { X = 3, Label = "three" });
        string xml = writer.ToString ();

        if (!xml.Contains ("<X>3</X>")) return 1;
        if (!xml.Contains ("<Label>three</Label>")) return 2;

        var point = (Point) serializer.Deserialize (new StringReader (xml));
        if (point.X != 3) return 3;
        if (point.Label != "three") return 4;

        return 0;
    }
}
