namespace WoofWare.PawPrint

open System
open System.Collections.Generic
open System.Reflection.Metadata
open System.Text

/// <summary>
/// Decodes the strings a <c>MetadataReader</c> reads, answering equal ones with one string. A reader
/// decodes a string afresh each time it is asked for one, and reading a whole image asks for the name
/// of a namespace or a parameter once for every row that names it.
/// </summary>
/// <remarks>
/// For one <c>MetadataReader</c>, on one thread, until <c>StopSharing</c>. After that it decodes as
/// SRM's own decoder does, and may be used from any thread.
/// </remarks>
type internal SharingStringDecoder () =
    inherit MetadataStringDecoder (Encoding.UTF8)

    // Keyed by the string rather than by where its bytes are: the reader decodes some of the names in a
    // Windows metadata image from a pooled buffer, so one address can hold different strings in turn.
    let mutable shared : Dictionary<string, string> option =
        Some (Dictionary StringComparer.Ordinal)

    member _.StopSharing () : unit = shared <- None

    override _.GetString (bytes : nativeptr<byte>, byteCount : int) : string =
        let decoded = base.GetString (bytes, byteCount)

        match shared with
        | None -> decoded
        | Some shared ->
            match shared.TryGetValue decoded with
            | true, held -> held
            | false, _ ->
                shared.Add (decoded, decoded)
                decoded
