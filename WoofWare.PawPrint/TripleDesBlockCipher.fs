namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// A triple DES key, expanded into the subkeys the cipher uses.
type TripleDesKey =
    private
        {
            /// `KS` for each of the three keys in turn: 16 subkeys of 48 bits.
            Schedules : ImmutableArray<ImmutableArray<uint64>>
        }

/// Triple DES, the standard's TDEA, on one 8-byte block (FIPS 46-3).
[<RequireQualifiedAccess>]
module TripleDesBlockCipher =
    /// Bytes in a block.
    [<Literal>]
    let BlockSize = 8

    /// Bytes in a key, which is three DES keys.
    [<Literal>]
    let KeySize = 24

    // Every table is as the standard prints it, so bits are numbered from 1, which is the leftmost.

    let private initialPermutation : int[] =
        [|
            for first in [ 58 ; 60 ; 62 ; 64 ; 57 ; 59 ; 61 ; 63 ] do
                for i in 0..7 do
                    first - 8 * i
        |]

    let private inverseOf (permutation : int[]) : int[] =
        let inverse = Array.zeroCreate<int> permutation.Length
        permutation |> Array.iteri (fun i bit -> inverse.[bit - 1] <- i + 1)
        inverse

    let private finalPermutation : int[] = inverseOf initialPermutation

    /// `E`.
    let private expansion : int[] =
        [|
            for i in 0..7 do
                for j in 0..5 do
                    (4 * i + j + 31) % 32 + 1
        |]

    /// `P`.
    let private roundPermutation : int[] =
        [|
            16
            7
            20
            21
            29
            12
            28
            17
            1
            15
            23
            26
            5
            18
            31
            10
            2
            8
            24
            14
            32
            27
            3
            9
            19
            13
            30
            6
            22
            11
            4
            25
        |]

    /// `PC-1`, which leaves out the last bit of each byte of the key.
    let private keyPermutation1 : int[] =
        [|
            57
            49
            41
            33
            25
            17
            9
            1
            58
            50
            42
            34
            26
            18
            10
            2
            59
            51
            43
            35
            27
            19
            11
            3
            60
            52
            44
            36
            63
            55
            47
            39
            31
            23
            15
            7
            62
            54
            46
            38
            30
            22
            14
            6
            61
            53
            45
            37
            29
            21
            13
            5
            28
            20
            12
            4
        |]

    /// `PC-2`.
    let private keyPermutation2 : int[] =
        [|
            14
            17
            11
            24
            1
            5
            3
            28
            15
            6
            21
            10
            23
            19
            12
            4
            26
            8
            16
            7
            27
            20
            13
            2
            41
            52
            31
            37
            47
            55
            30
            40
            51
            45
            33
            48
            44
            49
            39
            56
            34
            53
            46
            42
            50
            36
            29
            32
        |]

    /// `S1` to `S8`: a hexadecimal digit for each entry, a row at a time.
    let private sboxes : byte[][] =
        [|
            "e4d12fb83a6c5907"
            + "0f74e2d1a6cb9538"
            + "41e8d62bfc973a50"
            + "fc8249175b3ea06d"
            "f18e6b34972dc05a"
            + "3d47f28ec01a69b5"
            + "0e7ba4d158c6932f"
            + "d8a13f42b67c05e9"
            "a09e63f51dc7b428"
            + "d709346a285ecbf1"
            + "d6498f30b12c5ae7"
            + "1ad069874fe3b52c"
            "7de3069a1285bc4f"
            + "d8b56f03472c1ae9"
            + "a690cb7df13e5284"
            + "3f06a1d8945bc72e"
            "2c417ab6853fd0e9"
            + "eb2c47d150fa3986"
            + "421bad78f9c5630e"
            + "b8c71e2d6f09a453"
            "c1af92680d34e75b"
            + "af427c9561de0b38"
            + "9ef528c3704a1db6"
            + "432c95fabe17608d"
            "4b2ef08d3c975a61"
            + "d0b7491ae35c2f86"
            + "14bdc37eaf680592"
            + "6bd814a7950fe23c"
            "d2846fb1a93e50c7"
            + "1fd8a374c56b0e92"
            + "7b419ce206adf358"
            + "21e74a8dfc90356b"
        |]
        |> Array.map (Seq.map (fun digit -> Convert.ToByte (string<char> digit, 16)) >> Seq.toArray)

    /// The bits of `value`, which has `width` of them, that `table` names.
    let private permute (table : int[]) (width : int) (value : uint64) : uint64 =
        (0UL, table)
        ||> Array.fold (fun result bit -> (result <<< 1) ||| ((value >>> (width - bit)) &&& 1UL))

    /// The key schedule, `KS`, of one DES key.
    let private schedule (key : uint64) : ImmutableArray<uint64> =
        let half = 0xFFFFFFFUL
        let chosen = permute keyPermutation1 64 key
        let mutable c = chosen >>> 28
        let mutable d = chosen &&& half
        let subkeys = ImmutableArray.CreateBuilder<uint64> 16

        for round = 1 to 16 do
            let shift =
                match round with
                | 1
                | 2
                | 9
                | 16 -> 1
                | _ -> 2

            let rotate (value : uint64) : uint64 =
                ((value <<< shift) ||| (value >>> (28 - shift))) &&& half

            c <- rotate c
            d <- rotate d
            subkeys.Add (permute keyPermutation2 56 ((c <<< 28) ||| d))

        subkeys.MoveToImmutable ()

    /// The cipher function, `f`.
    let private round (right : uint64) (subkey : uint64) : uint64 =
        let mixed = permute expansion 32 right ^^^ subkey
        let mutable substituted = 0UL

        for i = 0 to 7 do
            let six = int (mixed >>> (42 - 6 * i)) &&& 0x3F
            // The outer two bits choose the row, and the inner four the column.
            let row = ((six >>> 4) &&& 2) ||| (six &&& 1)
            let column = (six >>> 1) &&& 0xF
            substituted <- (substituted <<< 4) ||| uint64 sboxes.[i].[16 * row + column]

        permute roundPermutation 32 substituted

    /// DES of one block. Decryption is encryption with the subkeys in the opposite order.
    let private des (subkeys : ImmutableArray<uint64>) (direction : EvpCipherDirection) (block : uint64) : uint64 =
        let permuted = permute initialPermutation 64 block
        let mutable left = permuted >>> 32
        let mutable right = permuted &&& 0xFFFFFFFFUL

        for i = 0 to 15 do
            let subkey =
                match direction with
                | EvpCipherDirection.Encrypt -> subkeys.[i]
                | EvpCipherDirection.Decrypt -> subkeys.[15 - i]

            let next = left ^^^ round right subkey
            left <- right
            right <- next

        permute finalPermutation 64 ((right <<< 32) ||| left)

    /// `key` must be `KeySize` bytes. The last bit of each, which the standard makes a parity bit, is
    /// ignored.
    let expandKey (key : ImmutableArray<byte>) : TripleDesKey =
        if key.Length <> KeySize then
            invalidArg (nameof key) $"a triple DES key is %d{KeySize} bytes, not %d{key.Length}"

        {
            Schedules =
                [ 0 ; 8 ; 16 ]
                |> Seq.map (fun at -> schedule (BinaryPrimitives.ReadUInt64BigEndian (key.AsSpan (at, 8))))
                |> ImmutableArray.CreateRange
        }

    let private onBlock (run : uint64 -> uint64) (block : byte[]) : byte[] =
        if block.Length <> BlockSize then
            invalidArg (nameof block) $"a DES block is %d{BlockSize} bytes, not %d{block.Length}"

        let output = Array.zeroCreate<byte> BlockSize

        BinaryPrimitives.WriteUInt64BigEndian (
            Span<byte> output,
            run (BinaryPrimitives.ReadUInt64BigEndian (ReadOnlySpan<byte> block))
        )

        output

    /// `block` encrypted, in an array of its own. `block` must be 8 bytes.
    let encryptBlock (key : TripleDesKey) (block : byte[]) : byte[] =
        onBlock
            (des key.Schedules.[0] EvpCipherDirection.Encrypt
             >> des key.Schedules.[1] EvpCipherDirection.Decrypt
             >> des key.Schedules.[2] EvpCipherDirection.Encrypt)
            block

    /// `block` decrypted, in an array of its own. `block` must be 8 bytes.
    let decryptBlock (key : TripleDesKey) (block : byte[]) : byte[] =
        onBlock
            (des key.Schedules.[2] EvpCipherDirection.Decrypt
             >> des key.Schedules.[1] EvpCipherDirection.Encrypt
             >> des key.Schedules.[0] EvpCipherDirection.Decrypt)
            block
