namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Text

/// What a transform does to a dictionary word (RFC 7932 section 8).
[<RequireQualifiedAccess>]
type internal WordChange =
    /// The RFC's `Identity`.
    | Unchanged
    /// Leaves out this many of the word's first bytes, or all of them if it has fewer.
    | OmitFirst of int
    /// Leaves out this many of the word's last bytes, or all of them if it has fewer.
    | OmitLast of int
    /// The RFC's `FermentFirst`: the first character in upper case, near enough.
    | UppercaseFirst
    /// The RFC's `FermentAll`.
    | UppercaseAll

/// Brotli's static dictionary (RFC 7932 section 8 and its appendices), which a stream may copy from as if it came
/// before the stream's own output.
[<RequireQualifiedAccess>]
module internal BrotliDictionary =
    /// Appendix A: every word, the shorter first.
    let words : Lazy<ImmutableArray<byte>> =
        lazy
            (let assembly = typeof<WordChange>.Assembly
             let name = "WoofWare.PawPrint.BrotliDictionary.bin"

             use stream =
                 match assembly.GetManifestResourceStream name with
                 | null -> failwith $"BrotliDictionary: %s{assembly.FullName} embeds no %s{name}"
                 | stream -> stream

             let bytes = Array.zeroCreate<byte> (Checked.int stream.Length)
             stream.ReadExactly (bytes.AsSpan ())
             ImmutableArray.Create<byte> bytes)

    /// The base-two logarithm of how many words there are of each length from 0 to 24, or `None` if there are none.
    let private sizeBits : ImmutableArray<int option> =
        [
            yield! List.replicate 4 None

            for bits in
                [
                    10
                    10
                    11
                    11
                    10
                    10
                    10
                    10
                    10
                    9
                    9
                    8
                    7
                    7
                    8
                    7
                    7
                    6
                    6
                    5
                    5
                ] do
                Some bits
        ]
        |> ImmutableArray.CreateRange

    /// Where in `words` the words of each length begin.
    let private offsets : ImmutableArray<int> =
        sizeBits
        |> Seq.indexed
        |> Seq.scan
            (fun offset (length, bits) ->
                match bits with
                | None -> offset
                | Some bits -> offset + (length <<< bits)
            )
            0
        |> ImmutableArray.CreateRange

    /// Appendix B: each transform's prefix, what it does to the word, and its suffix.
    let transforms : ImmutableArray<ImmutableArray<byte> * WordChange * ImmutableArray<byte>> =
        let utf8 (text : string) : ImmutableArray<byte> =
            ImmutableArray.Create<byte> (Encoding.UTF8.GetBytes text)

        ImmutableArray.CreateRange (
            [
                "", WordChange.Unchanged, ""
                "", WordChange.Unchanged, " "
                " ", WordChange.Unchanged, " "
                "", WordChange.OmitFirst 1, ""
                "", WordChange.UppercaseFirst, " "
                "", WordChange.Unchanged, " the "
                " ", WordChange.Unchanged, ""
                "s ", WordChange.Unchanged, " "
                "", WordChange.Unchanged, " of "
                "", WordChange.UppercaseFirst, ""
                "", WordChange.Unchanged, " and "
                "", WordChange.OmitFirst 2, ""
                "", WordChange.OmitLast 1, ""
                ", ", WordChange.Unchanged, " "
                "", WordChange.Unchanged, ", "
                " ", WordChange.UppercaseFirst, " "
                "", WordChange.Unchanged, " in "
                "", WordChange.Unchanged, " to "
                "e ", WordChange.Unchanged, " "
                "", WordChange.Unchanged, "\""
                "", WordChange.Unchanged, "."
                "", WordChange.Unchanged, "\">"
                "", WordChange.Unchanged, "\n"
                "", WordChange.OmitLast 3, ""
                "", WordChange.Unchanged, "]"
                "", WordChange.Unchanged, " for "
                "", WordChange.OmitFirst 3, ""
                "", WordChange.OmitLast 2, ""
                "", WordChange.Unchanged, " a "
                "", WordChange.Unchanged, " that "
                " ", WordChange.UppercaseFirst, ""
                "", WordChange.Unchanged, ". "
                ".", WordChange.Unchanged, ""
                " ", WordChange.Unchanged, ", "
                "", WordChange.OmitFirst 4, ""
                "", WordChange.Unchanged, " with "
                "", WordChange.Unchanged, "'"
                "", WordChange.Unchanged, " from "
                "", WordChange.Unchanged, " by "
                "", WordChange.OmitFirst 5, ""
                "", WordChange.OmitFirst 6, ""
                " the ", WordChange.Unchanged, ""
                "", WordChange.OmitLast 4, ""
                "", WordChange.Unchanged, ". The "
                "", WordChange.UppercaseAll, ""
                "", WordChange.Unchanged, " on "
                "", WordChange.Unchanged, " as "
                "", WordChange.Unchanged, " is "
                "", WordChange.OmitLast 7, ""
                "", WordChange.OmitLast 1, "ing "
                "", WordChange.Unchanged, "\n\t"
                "", WordChange.Unchanged, ":"
                " ", WordChange.Unchanged, ". "
                "", WordChange.Unchanged, "ed "
                "", WordChange.OmitFirst 9, ""
                "", WordChange.OmitFirst 7, ""
                "", WordChange.OmitLast 6, ""
                "", WordChange.Unchanged, "("
                "", WordChange.UppercaseFirst, ", "
                "", WordChange.OmitLast 8, ""
                "", WordChange.Unchanged, " at "
                "", WordChange.Unchanged, "ly "
                " the ", WordChange.Unchanged, " of "
                "", WordChange.OmitLast 5, ""
                "", WordChange.OmitLast 9, ""
                " ", WordChange.UppercaseFirst, ", "
                "", WordChange.UppercaseFirst, "\""
                ".", WordChange.Unchanged, "("
                "", WordChange.UppercaseAll, " "
                "", WordChange.UppercaseFirst, "\">"
                "", WordChange.Unchanged, "=\""
                " ", WordChange.Unchanged, "."
                ".com/", WordChange.Unchanged, ""
                " the ", WordChange.Unchanged, " of the "
                "", WordChange.UppercaseFirst, "'"
                "", WordChange.Unchanged, ". This "
                "", WordChange.Unchanged, ","
                ".", WordChange.Unchanged, " "
                "", WordChange.UppercaseFirst, "("
                "", WordChange.UppercaseFirst, "."
                "", WordChange.Unchanged, " not "
                " ", WordChange.Unchanged, "=\""
                "", WordChange.Unchanged, "er "
                " ", WordChange.UppercaseAll, " "
                "", WordChange.Unchanged, "al "
                " ", WordChange.UppercaseAll, ""
                "", WordChange.Unchanged, "='"
                "", WordChange.UppercaseAll, "\""
                "", WordChange.UppercaseFirst, ". "
                " ", WordChange.Unchanged, "("
                "", WordChange.Unchanged, "ful "
                " ", WordChange.UppercaseFirst, ". "
                "", WordChange.Unchanged, "ive "
                "", WordChange.Unchanged, "less "
                "", WordChange.UppercaseAll, "'"
                "", WordChange.Unchanged, "est "
                " ", WordChange.UppercaseFirst, "."
                "", WordChange.UppercaseAll, "\">"
                " ", WordChange.Unchanged, "='"
                "", WordChange.UppercaseFirst, ","
                "", WordChange.Unchanged, "ize "
                "", WordChange.UppercaseAll, "."
                "\u00a0", WordChange.Unchanged, ""
                " ", WordChange.Unchanged, ","
                "", WordChange.UppercaseFirst, "=\""
                "", WordChange.UppercaseAll, "=\""
                "", WordChange.Unchanged, "ous "
                "", WordChange.UppercaseAll, ", "
                "", WordChange.UppercaseFirst, "='"
                " ", WordChange.UppercaseFirst, ","
                " ", WordChange.UppercaseAll, "=\""
                " ", WordChange.UppercaseAll, ", "
                "", WordChange.UppercaseAll, ","
                "", WordChange.UppercaseAll, "("
                "", WordChange.UppercaseAll, ". "
                " ", WordChange.UppercaseAll, "."
                "", WordChange.UppercaseAll, "='"
                " ", WordChange.UppercaseAll, ". "
                " ", WordChange.UppercaseFirst, "=\""
                " ", WordChange.UppercaseAll, "='"
                " ", WordChange.UppercaseFirst, "='"
            ]
            |> List.map (fun (prefix, change, suffix) -> utf8 prefix, change, utf8 suffix)
        )

    /// Puts the character at `index` in upper case, by the RFC's rough rule for UTF-8. The index of the next
    /// character, which may be past the end of `word`.
    let private uppercaseAt (word : byte[]) (index : int) : int =
        let flip (index : int) (bits : byte) : unit =
            if index < word.Length then
                word.[index] <- word.[index] ^^^ bits

        if word.[index] < 0xC0uy then
            if word.[index] >= byte<char> 'a' && word.[index] <= byte<char> 'z' then
                flip index 32uy

            index + 1
        elif word.[index] < 0xE0uy then
            flip (index + 1) 32uy
            index + 2
        else
            flip (index + 2) 5uy
            index + 3

    let private change (change : WordChange) (word : byte[]) : byte[] =
        match change with
        | WordChange.Unchanged -> word
        | WordChange.OmitFirst count -> Array.skip (min count word.Length) word
        | WordChange.OmitLast count -> Array.take (max 0 (word.Length - count)) word
        | WordChange.UppercaseFirst ->
            uppercaseAt word 0 |> ignore<int>
            word
        | WordChange.UppercaseAll ->
            let mutable index = 0

            while index < word.Length do
                index <- uppercaseAt word index

            word

    /// What a copy of `length` bytes from `address` bytes before the start of the dictionary's reach comes to. The
    /// address picks the word, of `length` bytes, and the transform, and the answer may be of another length than
    /// `length`, or empty. `None` if there is no such word or no such transform.
    let tryCopy (length : int) (address : int) : ImmutableArray<byte> option =
        if length < 0 || length >= sizeBits.Length then
            None
        else

        match sizeBits.[length] with
        | None -> None
        | Some bits ->

        let index = address &&& ((1 <<< bits) - 1)
        let transform = address >>> bits

        if transform >= transforms.Length then
            None
        else

        let prefix, wordChange, suffix = transforms.[transform]

        let word =
            words.Force().AsSpan(offsets.[length] + index * length, length).ToArray ()
            |> change wordChange

        Some (prefix.AddRange(word).AddRange suffix)
