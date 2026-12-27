namespace WoofWare.PawPrint

open System.Collections.Immutable

/// What one of the `z_stream`s that `libSystem.IO.Compression.Native` allocated is doing.
[<RequireQualifiedAccess>]
type ZLibStream =
    /// `inflateInit2` or `deflateInit2` refused its arguments, so zlib has no state for the stream, and answers every later call
    /// on it with `Z_STREAM_ERROR`.
    | Uninitialised
    | Inflating of InflateState
    /// `message` is the stream's `msg`: what zlib said of the last call that `deflate` answered with an error, since the stream
    /// was begun or reset.
    | Deflating of DeflateState * message : string option

/// Every live `z_stream`, keyed by the native block whose address the guest holds as `internalState`.
type ZLibStreamRegistry =
    private
        {
            Streams : ImmutableDictionary<NativeMemoryBlockId, ZLibStream>
            /// Where each message of zlib's or Zstandard's is. A message is a string constant in the C, so it has one
            /// address however often it is reported, and is never freed.
            Messages : ImmutableDictionary<string, NativeMemoryBlockId>
        }

[<RequireQualifiedAccess>]
module ZLibStreamRegistry =
    let empty : ZLibStreamRegistry =
        {
            Streams = ImmutableDictionary.Empty
            Messages = ImmutableDictionary.Empty
        }

    /// The stream `block` holds, if it holds one.
    let tryGet (block : NativeMemoryBlockId) (registry : ZLibStreamRegistry) : ZLibStream option =
        match registry.Streams.TryGetValue block with
        | true, stream -> Some stream
        | false, _ -> None

    /// `block` now holds `stream`, whether or not it held one before.
    let set (block : NativeMemoryBlockId) (stream : ZLibStream) (registry : ZLibStreamRegistry) : ZLibStreamRegistry =
        { registry with
            Streams = registry.Streams.SetItem (block, stream)
        }

    /// `block` holds no stream any more.
    let remove (block : NativeMemoryBlockId) (registry : ZLibStreamRegistry) : ZLibStreamRegistry =
        { registry with
            Streams = registry.Streams.Remove block
        }

    /// Where `message` is, if it has been given a place.
    let tryMessage (message : string) (registry : ZLibStreamRegistry) : NativeMemoryBlockId option =
        match registry.Messages.TryGetValue message with
        | true, block -> Some block
        | false, _ -> None

    /// `message` is at `block`.
    let withMessage
        (message : string)
        (block : NativeMemoryBlockId)
        (registry : ZLibStreamRegistry)
        : ZLibStreamRegistry
        =
        { registry with
            Messages = registry.Messages.SetItem (message, block)
        }
