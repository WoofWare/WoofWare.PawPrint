namespace WoofWare.PawPrint

/// What the integers that zlib's functions take mean.
[<RequireQualifiedAccess>]
module internal ZLibArguments =
    /// `inflateInit2`'s and `inflateReset2`'s `windowBits`, or `None` if they answer it with `Z_STREAM_ERROR`.
    let inflateFormat (windowBits : int) : InflateFormat option =
        /// 0 takes the window from a zlib header.
        let orFromHeader (format : WindowBits option -> InflateFormat) (exponent : int) : InflateFormat option =
            if exponent = 0 then
                Some (format None)
            else
                WindowBits.tryCreate exponent |> Option.map (Some >> format)

        // The least integer is its own negative, and no window.
        if windowBits < 0 then
            WindowBits.tryCreate -windowBits |> Option.map InflateFormat.Raw
        elif windowBits < 16 then
            orFromHeader InflateFormat.Zlib windowBits
        elif windowBits < 32 then
            // A gzip header does not say, and then zlib uses the largest.
            orFromHeader (Option.defaultValue WindowBits.largest >> InflateFormat.Gzip) (windowBits - 16)
        else
            orFromHeader InflateFormat.ZlibOrGzip (windowBits - 32)

    /// The arguments of `deflateInit2`, in its order. `None` if it answers them with `Z_STREAM_ERROR` because of what one of
    /// them is, without regard to the others.
    let deflateSettings
        (level : int)
        (method : int)
        (windowBits : int)
        (memLevel : int)
        (strategy : int)
        : DeflateSettings option
        =
        let format, exponent =
            if windowBits < 0 then
                // As above.
                DeflateFormat.Raw, -windowBits
            elif windowBits > 15 then
                DeflateFormat.Gzip, windowBits - 16
            else
                DeflateFormat.Zlib, windowBits

        let strategy =
            match strategy with
            | 0 -> Some DeflateStrategy.Default
            | 1 -> Some DeflateStrategy.Filtered
            | 2 -> Some DeflateStrategy.HuffmanOnly
            | 3 -> Some DeflateStrategy.RunLength
            | 4 -> Some DeflateStrategy.Fixed
            | _ -> None

        match WindowBits.tryCreate exponent, strategy with
        | Some window, Some strategy when method = 8 ->
            Some
                {
                    Format = format
                    // `Z_DEFAULT_COMPRESSION`.
                    Level = (if level = -1 then 6 else level)
                    Strategy = strategy
                    Window = window
                    MemoryLevel = memLevel
                }
        | _ -> None

    /// `deflate`'s `flush`, or `None` if it answers it with `Z_STREAM_ERROR`.
    let deflateFlush (flush : int) : DeflateFlush option =
        match flush with
        | 0 -> Some DeflateFlush.NoFlush
        | 1 -> Some DeflateFlush.Partial
        | 2 -> Some DeflateFlush.Sync
        | 3 -> Some DeflateFlush.Full
        | 4 -> Some DeflateFlush.Finish
        | 5 -> Some DeflateFlush.Block
        | _ -> None
