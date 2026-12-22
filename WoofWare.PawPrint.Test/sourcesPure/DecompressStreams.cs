using System;
using System.IO;
using System.IO.Compression;
using System.Text;

// Decompression through System.IO.Compression: each wrapper of deflate data, a zip archive, and streams that end early
// or are corrupt. Python's zlib, gzip and zipfile modules made the data.
public static class Program
{
    private static readonly byte[] Raw = Convert.FromBase64String(
        "Zddbjhw3DAXQ/6yilyA+RFHZTYBMEAOGjcQTIMtPB11X7nvrcwBOtYqnxMfXL98+HuPx/Y/H558fj8+Pfz9/ff75469/fvv74/fH"
        + "lx+P8cvX/0OMQ+w9xF4hziH+HpKvkOCQeA/Zr5DkkKQfqlfM5Jj5HuPzFVMcU+8xcT1nccyiE1/naY7p95i6XmtzzH6P6Ss7Jkk2"
        + "yrIN5FkTzZl2PE2SbZRty+tgJgm34HRe72iSdOOs7ytdJnk3Tjwyb5J6K/bB0yT7Run3xtkEwEggHG8qBrYZHN+oKDgpJBRcFJwU"
        + "MvE0/eT5m+/rbC4KTgrTrzd1UXBSmOvKm4uCk0JBwUXBSaHO00TBSWGds4mCk8I6byoKzlcBeQtRCFLYUAhRCFLYMA1RCL4LA59I"
        + "aPXhyzDwxYU4BN8GwwccAhGTryokQiSiOA7XK4QiiMICtzXEIlruPt5XMIIwbKKWpGgkV6YCRwpHcmkqVLoUj2SPhaqZ4pHs0ajA"
        + "qS1BqhOqeYpHcnka8EjxSK5Phi6T4pFcoHzgfOKR5OEx8L7ikeThOa78TfGYg+snPKZ4TPLwOs8Tj0kevnC+KR4zuCDjfad4TPLw"
        + "fbq0tmnyiOMxxWNyrzb4TvGYSzoBzicekztG4Pub4jG5ZSS+5xKPGtxa4FHiUeQRC/etxKPIIxr3t8SjyCM26kGJRyX3NNSXEo8i"
        + "jzz1qnR0Io8M1L8Sj+L5KVFPSzyKPLJQn0s8ijxyod4v8Vjcw0/7WOKxyGMOdKMlHos8pqG5LfFY3MYDvXKJx+I+nmi9SzwWeczT"
        + "yZd4rOK54DxPx1nymPucTzwWz7TjvK94rM2DBvLX4tGDZ2R4tHg0edSEb4tHO08u+F5aPJo8qvH9tXg0eayB77nFoyePQvBo8Wjy"
        + "WIH71uLRPFpN3N/WFYNnq4V60OLR5LE26ssWjz14H4HHFo9NHu2of1s8tvNQd7Yg8djk0YX6vMVjk0c36v0Wjz15SoTHFo9NHs+0"
        + "4HniscljJ/rbFo/dPHaiX25d+8hj9zib3231093vbH9D179hMsz+fKqugEPm3sRBbegaOGT0Lbz78780NGVKRjpt6Do4eAC2I/T8"
        + "AQ3lGdg8zlN1LRw8Bj/n23NWXQ0HT8JWdTKg6+HgYdj67Om3RV02dX/b1W/Lumzrcfb128IuG7vPs7PflnbZ2n2dvf22uMvm7vvs"
        + "7rflnbd3i5/7+22B5w3eIs8Of1viTZeWs8ffFnne5C322eVvyzxv85b27BX/AQ==");

    private static readonly byte[] ZLib = Convert.FromBase64String(
        "eJxl11uOHDcMBdD/rKKXID7ER3YTIBPEgGEj8QTI8tNBF+W+tz4H4FSreEqU7tcv3z4e6/H9j8fnnx+Pz49/P399/vnjr39++/vj"
        + "98eXH4/1y9f/SwRL5L1EXiWKJfpe4q8SwxJ7L+lXiWOJww/Fq2ZjzX6v0f2qCayJ9xq7npNYk7Diaz2FNfVeE9drNdb0e01d3RFq"
        + "skCXZU2fudHYaZ2nUbMFui1+LUyo4WLYzusdhZou2PW+2iXUd8HGT+eFWi+BPvM06r5A+7VmbQQgIGA6b0oG0gg+3ygpKCj4KCgp"
        + "KCi4z9P4k8dvvq61KSkoKGy93lRJQUFh59U3JQUFhRgFJQUFhThPIwUFhTxrIwUFhTxvSgqKW2H6ZqRgoNCjYKRgoNBjaqRguBfW"
        + "fCLG0wc3w5ovzsjBcDfIfMBGELZxq46EkYQF1s32MqIwoBCb3WpkYUV7f96XMAwwZM8scdJwnEwxHE4cjqMpZtI5eTh65ExNJw9H"
        + "j5oJ7Hwk0HSaae7k4Tie1ng4eTjOJ5lTxsnDcUDpmvWRh4OH2pr3JQ8HD/V19W+TxwYP3eOxyWODh8Z5Hnls8NCc9W3y2OChNe+7"
        + "yWODh/Y5pfmYBg87Hps8Np7VMr6bPDZ4PE+CWR95bDwxbL6/TR4bjwyf7znII8DDzv4I8gjwsJz9FuQR4GE1+zfII8DDeuZBkEeA"
        + "h6+ZL0EeAR5+5lXw1Qk83Gb+BXkE3p985mmQR4CHx8znII8AD8+Z90keiWf4OT6SPBI89prTKMkjwWPLHG5JHonHuM1ZmeSReI77"
        + "HL1JHgke+5zkSR4JHjvP8/g6Cx67z/rII/FOu877kkeCx5Pt6l+RR4FHnEtVkUeBR+zxLfIo8Iic76XIo8Ajar6/Io8Cj1zzPRd5"
        + "FHjk2R9FHgUeabPfijwKr1Z79m9xxMC7Vc48KPIo8Mie+dLk0eBRJ2o0eTR4lM78a/Jo8Cg/KYg8GjwqZj43eTR4VM28b/Jo8Ohz"
        + "fjR5NHg82zLPI48Gj/Y535o8Gjw65rxsjn3g0bVO8rtFP85+J/0tjn8LL1lLfz6VI+Cie6/PQmVxDFx09Y159+d/cSnetlZNO2Vx"
        + "HFx4AZYj9PwBLsU7sKidp3IsXHgNft5vz1o5Gi68CUvE6QDHw4WXYamT029BnZK6vmX1W1intG4nr98COyV23Sez30I7pXbNk9tv"
        + "wZ2Su/bJ7rfwjuld7Gd+vwV4TPBifjL8LcQLh5aT429BHpO8WJ8sfwvzmObF5XlW/AeIvblT");

    // Two members, one after the other.
    private static readonly byte[] GZip = Convert.FromBase64String(
        "H4sIAAAAAAAC/12SW2oEMQwE/3MKH2G6/Rg7twlkliwsWTY7gRw/CZbArc+BQiNV+Xb9PNKW7pd0fhzpPH7O17/P5+P77et4T9dn"
        + "2l5u/wgUwYpgIlSEK1ImkhXJKzImUhQp8qM2mapMXRnWyTRl2spkm7Mrs8vGtk9Xpq9Ms7OGMmNlutlBkAyxjM09R9Fqmj4tyIbY"
        + "RrHFEIQjq067EUE61PowXQjeoeLdPIJ6NO3j04J9iH523y0EgBTI9EtDAwwN7m80VKBUKF6BoQKlQik+LT55ffPddmOoQKlQaZcy"
        + "VKBUqLt5Y6hAqdC8ArXCL5J/T3joAwAAH4sIAAAAAAAC/13XXW4UMRAE4HdOMUeYbvcvt0FiEZEQCBIkjs9ETJutetyo1rH92e3e"
        + "Q+N4/fn706/H5+Pl9YiMD99evj8OzePHl+Pt6+N4e/x5+/j++SmW2nesKFYQK7tjTbF+jpXJv9g6MXZ9for1ed4xoZhALGY0pZg+"
        + "x+TUe3JrUW5hru61LqOcQU783rrllHPIqfqdC8oF5nrGI4oFFLJi5kcWCyzEbNZLGAswxPXePyMNAw2J4TDiMMFczXjkYeiRcc/P"
        + "yMPQo+xer5GHoUeve/+MPAw89BwPIw8DDxWZ8cjDwEP1nPmRh4GHrnPWSx4GHmrnvX9OHg4e6uPh5OHgobHHIw8HD82Zn5OHg4fW"
        + "rNfJw8FDe/bPycPBY20PJw8HjyXj6+Th4LF0zouTh4PHWnP+nDwcPJbNeQ7yCPBY+34EeQR4rJz7FuQR4LFq7m+QR4DH6qkHQR4B"
        + "HnZOfQnyCPCwXa+CPAI8bE39C/II8DCbehrkEeBhMfU5yCPAw3LqfZJHgoft5yPJI8HDz3mNkjwSPFzmcUvySPDwNW9lkkeCh9s8"
        + "vUkeCR4e45HkkeDhuccjjwQP7z0/8kjwiHOvlzwSPC62e/+KPAo8wsajyKPAI3x8izxKsXOZ81LkUeARNeevyKPAI885z0Ue5dgK"
        + "jUeRR4FHrrlvRR6FrZXP/S3yKOytcupBkUeBR/bUlyaPBo+S8WjyaPAonfrX5NGKTd3U0yaPBo+Kqc9NHg0eVVPvmzzasUscjyaP"
        + "Bo9rW2Y88mjwaJv3rcmjC9vOeS+bPBo8uub9vTYcg+9/gM7zHBI5haNCzez/UZWj1PfaTFTOxVFqfWPWfn2Lo0Zd8mynnM5RbIBl"
        + "C13/gKPYA4uuPWpyFNvgq7/dcy2OYicsEXsHmqPYDEvNab+mTVFBLd0XSIS1BLV06R6VtQS11Oeai7CWoJbmVI5rMzhq9NtiitH1"
        + "s4WjqLV2fbv2jaOotcz3qKwl/KOl9lxZS1Brte4dYC1BLZPrrfgLR2iAbdIOAAA=");

    private static readonly byte[] Zip = Convert.FromBase64String(
        "UEsDBBQAAAAIAAAAIVy24YVqtAMAALoSAAAIAAAAdGV4dC50eHRl11uOHDcMBdD/rKKXID7ER3YTIBPEgGEj8QTI8tNBF+W+tz4H"
        + "4FSreEqU7tcv3z4e6/H9j8fnnx+Pz49/P399/vnjr39++/vj98eXH4/1y9f/SwRL5L1EXiWKJfpe4q8SwxJ7L+lXiWOJww/Fq2Zj"
        + "zX6v0f2qCayJ9xq7npNYk7Diaz2FNfVeE9drNdb0e01d3RFqskCXZU2fudHYaZ2nUbMFui1+LUyo4WLYzusdhZou2PW+2iXUd8HG"
        + "T+eFWi+BPvM06r5A+7VmbQQgIGA6b0oG0gg+3ygpKCj4KCgpKCi4z9P4k8dvvq61KSkoKGy93lRJQUFh59U3JQUFhRgFJQUFhThP"
        + "IwUFhTxrIwUFhTxvSgqKW2H6ZqRgoNCjYKRgoNBjaqRguBfWfCLG0wc3w5ovzsjBcDfIfMBGELZxq46EkYQF1s32MqIwoBCb3Wpk"
        + "YUV7f96XMAwwZM8scdJwnEwxHE4cjqMpZtI5eTh65ExNJw9Hj5oJ7Hwk0HSaae7k4Tie1ng4eTjOJ5lTxsnDcUDpmvWRh4OH2pr3"
        + "JQ8HD/V19W+TxwYP3eOxyWODh8Z5Hnls8NCc9W3y2OChNe+7yWODh/Y5pfmYBg87Hps8Np7VMr6bPDZ4PE+CWR95bDwxbL6/TR4b"
        + "jwyf7znII8DDzv4I8gjwsJz9FuQR4GE1+zfII8DDeuZBkEeAh6+ZL0EeAR5+5lXw1Qk83Gb+BXkE3p985mmQR4CHx8znII8AD8+Z"
        + "90keiWf4OT6SPBI89prTKMkjwWPLHG5JHonHuM1ZmeSReI77HL1JHgke+5zkSR4JHjvP8/g6Cx67z/rII/FOu877kkeCx5Pt6l+R"
        + "R4FHnEtVkUeBR+zxLfIo8Iic76XIo8Ajar6/Io8Cj1zzPRd5FHjk2R9FHgUeabPfijwKr1Z79m9xxMC7Vc48KPIo8Mie+dLk0eBR"
        + "J2o0eTR4lM78a/Jo8Cg/KYg8GjwqZj43eTR4VM28b/Jo8OhzfjR5NHg82zLPI48Gj/Y535o8Gjw65rxsjn3g0bVO8rtFP85+J/0t"
        + "jn8LL1lLfz6VI+Cie6/PQmVxDFx09Y159+d/cSnetlZNO2VxHFx4AZYj9PwBLsU7sKidp3IsXHgNft5vz1o5Gi68CUvE6QDHw4WX"
        + "YamT029BnZK6vmX1W1intG4nr98COyV23Sez30I7pXbNk9tvwZ2Su/bJ7rfwjuld7Gd+vwV4TPBifjL8LcQLh5aT429BHpO8WJ8s"
        + "fwvzmObF5XlW/AdQSwECFAMUAAAACAAAACFctuGFarQDAAC6EgAACAAAAAAAAAAAAAAAgAEAAAAAdGV4dC50eHRQSwUGAAAAAAEA"
        + "AQA2AAAA2gMAAAAA");

    private static byte[] Plain()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 120; i++)
        {
            text.Append("line ").Append(i).Append(" of the text: ").Append(i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static bool ReadsAs(Stream stream, byte[] expected, int chunk)
    {
        byte[] buffer = new byte[chunk];
        int total = 0;
        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) return total == expected.Length;
            if (total + read > expected.Length) return false;
            if (!buffer.AsSpan(0, read).SequenceEqual(expected.AsSpan(total, read))) return false;
            total += read;
        }
    }

    public static int Main(string[] args)
    {
        byte[] plain = Plain();

        using (var stream = new DeflateStream(new MemoryStream(Raw), CompressionMode.Decompress))
        {
            if (!ReadsAs(stream, plain, 4096)) return 1;
        }

        using (var stream = new ZLibStream(new MemoryStream(ZLib), CompressionMode.Decompress))
        {
            if (!ReadsAs(stream, plain, 700)) return 2;
        }

        using (var stream = new GZipStream(new MemoryStream(GZip), CompressionMode.Decompress))
        {
            if (!ReadsAs(stream, plain, 10000)) return 3;
        }

        using (var archive = new ZipArchive(new MemoryStream(Zip), ZipArchiveMode.Read))
        {
            if (archive.Entries.Count != 1 || archive.Entries[0].Length != plain.Length) return 4;
            using Stream stream = archive.GetEntry("text.txt").Open();
            if (!ReadsAs(stream, plain, 4096)) return 5;
        }

        byte[] corrupt = (byte[])ZLib.Clone();
        corrupt[corrupt.Length - 1] ^= 1;
        try
        {
            using var stream = new ZLibStream(new MemoryStream(corrupt), CompressionMode.Decompress);
            ReadsAs(stream, plain, 4096);
            return 6;
        }
        catch (InvalidDataException)
        {
        }

        try
        {
            using var stream = new ZLibStream(new MemoryStream(ZLib, 0, 200), CompressionMode.Decompress);
            // Whether running out of input throws or ends the stream has varied between runtimes.
            if (ReadsAs(stream, plain, 4096)) return 7;
        }
        catch (InvalidDataException)
        {
        }

        return 0;
    }
}
