namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// How long an AES key is, which is the only parameter of the block cipher.
[<RequireQualifiedAccess>]
type AesKeySize =
    | Aes128
    | Aes192
    | Aes256

    override this.ToString () =
        match this with
        | AesKeySize.Aes128 -> "AES-128"
        | AesKeySize.Aes192 -> "AES-192"
        | AesKeySize.Aes256 -> "AES-256"

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module AesKeySize =
    let bytes (size : AesKeySize) : int =
        match size with
        | AesKeySize.Aes128 -> 16
        | AesKeySize.Aes192 -> 24
        | AesKeySize.Aes256 -> 32

/// An AES key, expanded into the round keys the cipher uses.
type internal AesKey =
    private
        {
            /// `4 * (rounds + 1)` words of four bytes.
            RoundKeys : ImmutableArray<byte>
        }

/// AES on one 16-byte block (FIPS 197).
[<RequireQualifiedAccess>]
module internal AesBlockCipher =
    /// Bytes in a block, whatever the size of the key.
    [<Literal>]
    let BlockSize = 16

    /// Multiplication in GF(2^8), modulo x^8 + x^4 + x^3 + x + 1.
    let private multiply (a : byte) (b : byte) : byte =
        let mutable product = 0
        let mutable a = int a

        for bit = 0 to 7 do
            if (int b >>> bit) &&& 1 = 1 then
                product <- product ^^^ a

            a <- a <<< 1

            if a &&& 0x100 <> 0 then
                a <- a ^^^ 0x11B

        byte product

    /// `SBOX`: the multiplicative inverse, or 0 for 0, then an affine transformation.
    let private sbox : byte[] =
        Array.init
            256
            (fun x ->
                let inverse =
                    seq { 0..255 }
                    |> Seq.tryFind (fun y -> multiply (byte x) (byte y) = 1uy)
                    |> Option.defaultValue 0

                let rotated (by : int) : int =
                    ((inverse <<< by) ||| (inverse >>> (8 - by))) &&& 0xFF

                byte (inverse ^^^ rotated 1 ^^^ rotated 2 ^^^ rotated 3 ^^^ rotated 4 ^^^ 0x63)
            )

    let private inverseSbox : byte[] =
        let inverse = Array.zeroCreate<byte> 256
        sbox |> Array.iteri (fun x y -> inverse.[int y] <- byte x)
        inverse

    let private timesTable (factor : byte) : byte[] =
        Array.init 256 (fun x -> multiply (byte x) factor)

    let private times2 = timesTable 2uy
    let private times3 = timesTable 3uy
    let private times9 = timesTable 9uy
    let private times11 = timesTable 11uy
    let private times13 = timesTable 13uy
    let private times14 = timesTable 14uy

    /// `KEYEXPANSION`. `key` must be 16, 24 or 32 bytes.
    let expandKey (key : ImmutableArray<byte>) : AesKey =
        let rounds =
            match key.Length with
            | 16 -> 10
            | 24 -> 12
            | 32 -> 14
            | other -> invalidArg (nameof key) $"an AES key is 16, 24 or 32 bytes, not %d{other}"

        let keyWords = key.Length / 4
        let w = Array.zeroCreate<byte> (16 * (rounds + 1))
        key.CopyTo w

        let mutable roundConstant = 1uy

        for i = keyWords to w.Length / 4 - 1 do
            let previous = 4 * (i - 1)
            let mutable a = w.[previous]
            let mutable b = w.[previous + 1]
            let mutable c = w.[previous + 2]
            let mutable d = w.[previous + 3]

            if i % keyWords = 0 then
                let first = a
                a <- sbox.[int b] ^^^ roundConstant
                b <- sbox.[int c]
                c <- sbox.[int d]
                d <- sbox.[int first]
                roundConstant <- times2.[int roundConstant]
            elif keyWords > 6 && i % keyWords = 4 then
                a <- sbox.[int a]
                b <- sbox.[int b]
                c <- sbox.[int c]
                d <- sbox.[int d]

            let back = 4 * (i - keyWords)
            w.[4 * i] <- w.[back] ^^^ a
            w.[4 * i + 1] <- w.[back + 1] ^^^ b
            w.[4 * i + 2] <- w.[back + 2] ^^^ c
            w.[4 * i + 3] <- w.[back + 3] ^^^ d

        {
            RoundKeys = ImmutableArray.CreateRange w
        }

    let private addRoundKey (key : AesKey) (round : int) (state : byte[]) : unit =
        for i = 0 to 15 do
            state.[i] <- state.[i] ^^^ key.RoundKeys.[16 * round + i]

    // The state is held by columns, so byte `row + 4 * column` is the standard's s[row, column].

    /// `SUBBYTES` and `SHIFTROWS`.
    let private substituteAndShift (state : byte[]) : unit =
        let before = Array.copy state

        for column = 0 to 3 do
            for row = 0 to 3 do
                state.[row + 4 * column] <- sbox.[int before.[row + 4 * ((column + row) % 4)]]

    /// `INVSHIFTROWS` and `INVSUBBYTES`.
    let private inverseSubstituteAndShift (state : byte[]) : unit =
        let before = Array.copy state

        for column = 0 to 3 do
            for row = 0 to 3 do
                state.[row + 4 * ((column + row) % 4)] <- inverseSbox.[int before.[row + 4 * column]]

    let private mixColumns (state : byte[]) : unit =
        for column = 0 to 3 do
            let at = 4 * column
            let a = int state.[at]
            let b = int state.[at + 1]
            let c = int state.[at + 2]
            let d = int state.[at + 3]
            state.[at] <- times2.[a] ^^^ times3.[b] ^^^ byte c ^^^ byte d
            state.[at + 1] <- byte a ^^^ times2.[b] ^^^ times3.[c] ^^^ byte d
            state.[at + 2] <- byte a ^^^ byte b ^^^ times2.[c] ^^^ times3.[d]
            state.[at + 3] <- times3.[a] ^^^ byte b ^^^ byte c ^^^ times2.[d]

    let private inverseMixColumns (state : byte[]) : unit =
        for column = 0 to 3 do
            let at = 4 * column
            let a = int state.[at]
            let b = int state.[at + 1]
            let c = int state.[at + 2]
            let d = int state.[at + 3]
            state.[at] <- times14.[a] ^^^ times11.[b] ^^^ times13.[c] ^^^ times9.[d]
            state.[at + 1] <- times9.[a] ^^^ times14.[b] ^^^ times11.[c] ^^^ times13.[d]
            state.[at + 2] <- times13.[a] ^^^ times9.[b] ^^^ times14.[c] ^^^ times11.[d]
            state.[at + 3] <- times11.[a] ^^^ times13.[b] ^^^ times9.[c] ^^^ times14.[d]

    let private rounds (key : AesKey) : int = key.RoundKeys.Length / 16 - 1

    let private requireBlock (block : byte[]) : unit =
        if block.Length <> BlockSize then
            invalidArg (nameof block) $"an AES block is %d{BlockSize} bytes, not %d{block.Length}"

    /// `CIPHER`: `block` encrypted, in an array of its own. `block` must be 16 bytes.
    let encryptBlock (key : AesKey) (block : byte[]) : byte[] =
        requireBlock block
        let state = Array.copy block
        let rounds = rounds key
        addRoundKey key 0 state

        for round = 1 to rounds do
            substituteAndShift state

            if round < rounds then
                mixColumns state

            addRoundKey key round state

        state

    /// `INVCIPHER`: `block` decrypted, in an array of its own. `block` must be 16 bytes.
    let decryptBlock (key : AesKey) (block : byte[]) : byte[] =
        requireBlock block
        let state = Array.copy block
        let rounds = rounds key
        addRoundKey key rounds state

        for round = rounds - 1 downto 0 do
            inverseSubstituteAndShift state
            addRoundKey key round state

            if round > 0 then
                inverseMixColumns state

        state
