using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

// Wire formats used by the lyric services. Reference formats and test interoperability:
// https://github.com/lyswhut/lx-music-desktop/tree/master/src/renderer/utils/musicSdk
internal static class LyricCodecs
{
    // MRC is hex-encoded, with signed 64-bit XXTEA words carrying UTF-16LE characters.
    internal static string DecodeMrc(string hex)
    {
        hex = hex.Trim();
        if (hex.StartsWith('[')) return hex;
        if (hex.Length is < 32 or > 262144 || hex.Length % 16 != 0) return "";
        var words = new long[hex.Length / 16];
        for (int i = 0; i < words.Length; i++)
            if (!long.TryParse(hex.AsSpan(i * 16, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out words[i]))
                return "";
        ReadOnlySpan<long> key = [27303562373562475, 18014862372307051, 22799692160172081, 34058940340699235];
        const long delta = 0x9E3779B9;
        long y = words[0];
        for (long sum = (6 + 52 / words.Length) * delta; sum != 0; sum -= delta)
        {
            int e = (int)(sum >> 2 & 3);
            for (int i = words.Length - 1; i >= 0; i--)
            {
                long z = words[i == 0 ? words.Length - 1 : i - 1];
                long mix = unchecked(((z >> 5 ^ y << 2) + (y >> 3 ^ z << 4)) ^
                                     ((sum ^ y) + (key[(i & 3) ^ e] ^ z)));
                y = words[i] = unchecked(words[i] - mix);
            }
        }
        var bytes = new byte[words.Length * 8];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8), words[i]);
        return Encoding.Unicode.GetString(bytes).Trim('\uFEFF', '\0');
    }

    // QRC uses a nonstandard EDE3 variant. Each 32-bit half is little-endian and
    // two substitution entries (S2[23], S4[53]) differ from standard DES.
    internal static class Qrc
    {
        private static readonly byte[] Initial = [
            58,50,42,34,26,18,10,2, 60,52,44,36,28,20,12,4, 62,54,46,38,30,22,14,6, 64,56,48,40,32,24,16,8,
            57,49,41,33,25,17,9,1, 59,51,43,35,27,19,11,3, 61,53,45,37,29,21,13,5, 63,55,47,39,31,23,15,7];
        private static readonly byte[] Final = [
            40,8,48,16,56,24,64,32, 39,7,47,15,55,23,63,31, 38,6,46,14,54,22,62,30, 37,5,45,13,53,21,61,29,
            36,4,44,12,52,20,60,28, 35,3,43,11,51,19,59,27, 34,2,42,10,50,18,58,26, 33,1,41,9,49,17,57,25];
        private static readonly uint[] Boxes = CreateBoxes();
        private static readonly ulong[] RoundKeys = CreateKeys();

        private static ulong Permute(ulong input, int bits, ReadOnlySpan<byte> positions)
        {
            ulong value = 0;
            foreach (int pos in positions)
                value = value << 1 | (input >> (bits - pos) & 1);
            return value;
        }

        private static ulong ReadBlock(ReadOnlySpan<byte> input) =>
            (ulong)BinaryPrimitives.ReadUInt32LittleEndian(input) << 32 | BinaryPrimitives.ReadUInt32LittleEndian(input[4..]);

        private static uint[] CreateBoxes()
        {
            string[] boxes = [
                "E4D12FB83A6C59070F74E2D1A6CB953841E8D62BFC973A50FC8249175B3EA06D",
                "F18E6B34972DC05A3D47F28FC01A69B50E7BA4D158C6932FD8A13F42B67C05E9",
                "A09E63F51DC7B428D709346A285ECBF1D6498F30B12C5AE71AD069874FE3B52C",
                "7DE3069A1285BC4FD8B56F03472C1AE9A690CB7DF13E52843F06AAD8945BC72E",
                "2C417AB6853FD0E9EB2C47D150FA3986421BAD78F9C5630EB8C71E2D6F09A453",
                "C1AF92680D34E75BAF427C9561DE0B389EF528C3704A1DB6432C95FABE17608D",
                "4B2EF08D3C975A61D0B7491AE35C2F8614BDC37EAF6805926BD814A7950FE23C",
                "D2846FB1A93E50C71FD8A374C56B0E927B419CE206ADF35821E74A8DFC90356B"];
            ReadOnlySpan<byte> p = [16,7,20,21,29,12,28,17,1,15,23,26,5,18,31,10,2,8,24,14,32,27,3,9,19,13,30,6,22,11,4,25];
            var table = new uint[512];
            for (int box = 0; box < 8; box++)
            for (int input = 0; input < 64; input++)
            {
                int cell = (input & 32) | (input & 1) << 4 | (input & 31) >> 1;
                int nibble = "0123456789ABCDEF".IndexOf(boxes[box][cell]);
                table[box * 64 + input] = (uint)Permute((ulong)nibble << (28 - box * 4), 32, p);
            }
            return table;
        }

        private static ulong[] CreateKeys()
        {
            ReadOnlySpan<byte> key = "!@#)(*$%123ZXC!@!@#)(NHL"u8;
            ReadOnlySpan<byte> pc1 = [
                57,49,41,33,25,17,9,1,58,50,42,34,26,18,10,2,59,51,43,35,27,19,11,3,60,52,44,36,
                63,55,47,39,31,23,15,7,62,54,46,38,30,22,14,6,61,53,45,37,29,21,13,5,28,20,12,4];
            ReadOnlySpan<byte> pc2 = [
                14,17,11,24,1,5,3,28,15,6,21,10,23,19,12,4,26,8,16,7,27,20,13,2,
                41,52,31,37,47,55,30,40,51,45,33,48,44,49,39,56,34,53,46,42,50,36,29,32];
            var keys = new ulong[48];
            for (int stage = 0; stage < 3; stage++)
            {
                ulong pair = Permute(ReadBlock(key[((2 - stage) * 8)..]), 64, pc1);
                ulong left = pair >> 28, right = pair & 0xFFFFFFF;
                for (int i = 0; i < 16; i++)
                {
                    int n = i is 0 or 1 or 8 or 15 ? 1 : 2;
                    left = (left << n | left >> (28 - n)) & 0xFFFFFFF;
                    right = (right << n | right >> (28 - n)) & 0xFFFFFFF;
                    // QRC indexes the second half from bit 27 rather than bit 28 in PC-2.
                    ulong pairForRound = left << 28 | (right << 1 & 0xFFFFFFF);
                    keys[stage * 16 + (stage == 1 ? i : 15 - i)] = Permute(pairForRound, 56, pc2);
                }
            }
            return keys;
        }

        internal static byte[] Decode(string hex)
        {
            if (hex.Length is 0 or > 262144 || hex.Length % 16 != 0) throw new InvalidDataException("QRC 数据不完整");
            byte[] bytes = Convert.FromHexString(hex);
            for (int at = 0; at < bytes.Length; at += 8)
            {
                Span<byte> block = bytes.AsSpan(at, 8);
                ulong pair = Permute(ReadBlock(block), 64, Initial);
                uint left = (uint)(pair >> 32), right = (uint)pair;
                for (int round = 0; round < 48; round++)
                {
                    ulong expanded = ((ulong)(right & 1) << 33) | (ulong)right << 1 | right >> 31;
                    ulong key = RoundKeys[round];
                    uint mix = 0;
                    for (int box = 0; box < 8; box++)
                    {
                        int bits = (int)((expanded >> (28 - 4 * box) ^ key >> (42 - 6 * box)) & 63);
                        mix |= Boxes[box * 64 + bits];
                    }
                    (left, right) = (right, left ^ mix);
                    if ((round & 15) == 15) (left, right) = (right, left);
                }
                ulong result = Permute((ulong)left << 32 | right, 64, Final);
                BinaryPrimitives.WriteUInt32LittleEndian(block, (uint)(result >> 32));
                BinaryPrimitives.WriteUInt32LittleEndian(block[4..], (uint)result);
            }
            return bytes;
        }
    }
}
