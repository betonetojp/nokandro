using System;
using System.Collections.Generic;
using System.Text;
using Android.Graphics;

namespace nokandro
{
    /// <summary>
    /// Minimal zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1-20)
    /// for offline rendering of bunker:// URIs into crisp Android Bitmaps.
    /// </summary>
    internal static class QrCodeGenerator
    {
        // ISO/IEC 18004 Table 9 constants for Error Correction Level M (index = version 1..20)
        private static readonly int[] EccCodewordsPerBlockM =
        [
            0,
            10, 16, 26, 18, 24, 16, 18, 22, 22, 26,
            30, 22, 22, 24, 24, 28, 28, 26, 26, 26
        ];

        private static readonly int[] NumBlocksM =
        [
            0,
            1, 1, 1, 2, 2, 4, 4, 4, 5, 5,
            5, 8, 9, 9, 10, 10, 11, 13, 14, 16
        ];

        public static Bitmap? RenderBitmap(string text, int targetSizePx, int quietZoneModules = 4)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var matrix = Encode(text);
            if (matrix == null) return null;

            int modules = matrix.GetLength(0);
            int totalModules = modules + quietZoneModules * 2;
            int scale = Math.Max(2, targetSizePx / totalModules);
            int imgSize = totalModules * scale;

            var pixels = new int[imgSize * imgSize];
            int white = unchecked((int)0xFFFFFFFF);
            int black = unchecked((int)0xFF000000);
            Array.Fill(pixels, white);

            for (int y = 0; y < modules; y++)
            {
                int pyStart = (y + quietZoneModules) * scale;
                for (int x = 0; x < modules; x++)
                {
                    if (!matrix[y, x]) continue;
                    int pxStart = (x + quietZoneModules) * scale;
                    for (int dy = 0; dy < scale; dy++)
                    {
                        int rowOffset = (pyStart + dy) * imgSize + pxStart;
                        for (int dx = 0; dx < scale; dx++)
                        {
                            pixels[rowOffset + dx] = black;
                        }
                    }
                }
            }

            var bmp = Bitmap.CreateBitmap(imgSize, imgSize, Bitmap.Config.Argb8888!);
            bmp.SetPixels(pixels, 0, imgSize, 0, 0, imgSize, imgSize);
            return bmp;
        }

        public static bool[,]? Encode(string text)
        {
            var payload = Encoding.UTF8.GetBytes(text);

            int version = -1;
            int dataCodewords = 0;
            for (int v = 1; v <= 20; v++)
            {
                int totalCw = GetNumRawDataModules(v) / 8;
                int eccCw = EccCodewordsPerBlockM[v] * NumBlocksM[v];
                int capCw = totalCw - eccCw;
                int charCountBits = v <= 9 ? 8 : 16;
                int requiredBits = 4 + charCountBits + payload.Length * 8;
                if (requiredBits <= capCw * 8)
                {
                    version = v;
                    dataCodewords = capCw;
                    break;
                }
            }

            if (version < 0) return null;

            // 1. Encode Byte mode bitstream
            var bits = new List<bool>(dataCodewords * 8);
            AppendBits(bits, 0b0100, 4); // Byte mode
            AppendBits(bits, payload.Length, version <= 9 ? 8 : 16);
            foreach (byte b in payload)
                AppendBits(bits, b, 8);

            int dataCapBits = dataCodewords * 8;
            int terminatorLen = Math.Min(4, dataCapBits - bits.Count);
            AppendBits(bits, 0, terminatorLen);
            while (bits.Count % 8 != 0)
                bits.Add(false);

            byte[] dataBytes = new byte[dataCodewords];
            for (int i = 0; i < bits.Count / 8; i++)
            {
                byte val = 0;
                for (int b = 0; b < 8; b++)
                    val = (byte)((val << 1) | (bits[i * 8 + b] ? 1 : 0));
                dataBytes[i] = val;
            }
            for (int i = bits.Count / 8, padIdx = 0; i < dataCodewords; i++, padIdx++)
                dataBytes[i] = (padIdx % 2 == 0) ? (byte)0xEC : (byte)0x11;

            // 2. Split into RS blocks, compute ECC, and interleave
            byte[] allCodewords = AddEccAndInterleave(dataBytes, version);

            // 3. Draw function patterns
            int size = version * 4 + 17;
            var modules = new bool[size, size];
            var isFunction = new bool[size, size];
            DrawFunctionPatterns(modules, isFunction, version);

            // 4. Place data codewords
            DrawCodewords(modules, isFunction, allCodewords);

            // 5. Evaluate all 8 masks and pick the lowest penalty
            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, isFunction, mask);
                DrawFormatBits(modules, isFunction, mask);
                int penalty = ComputePenaltyScore(modules);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                }
                ApplyMask(modules, isFunction, mask); // undo
            }

            ApplyMask(modules, isFunction, bestMask);
            DrawFormatBits(modules, isFunction, bestMask);
            return modules;
        }

        private static void AppendBits(List<bool> bits, int val, int len)
        {
            for (int i = len - 1; i >= 0; i--)
                bits.Add(((val >> i) & 1) != 0);
        }

        private static int GetNumRawDataModules(int ver)
        {
            int result = (16 * ver + 128) * ver + 64;
            if (ver >= 2)
            {
                int numAlign = ver / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (ver >= 7)
                    result -= 36;
            }
            return result;
        }

        private static int[] GetAlignmentPatternPositions(int ver)
        {
            if (ver == 1) return [];
            int numAlign = ver / 7 + 2;
            int step = ((ver * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2)) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            for (int i = numAlign - 1, pos = ver * 4 + 10; i >= 1; i--, pos -= step)
                result[i] = pos;
            return result;
        }

        private static byte[] AddEccAndInterleave(byte[] data, int ver)
        {
            int numBlocks = NumBlocksM[ver];
            int blockEccLen = EccCodewordsPerBlockM[ver];
            int rawCodewords = GetNumRawDataModules(ver) / 8;
            int numShortBlocks = numBlocks - rawCodewords % numBlocks;
            int shortBlockLen = rawCodewords / numBlocks;

            var blocks = new List<byte[]>(numBlocks);
            byte[] rsDiv = ReedSolomonComputeDivisor(blockEccLen);
            int k = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int datLen = shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1);
                var dat = new byte[datLen];
                Array.Copy(data, k, dat, 0, datLen);
                k += datLen;
                byte[] ecc = ReedSolomonComputeRemainder(dat, rsDiv);
                var block = new byte[datLen + blockEccLen];
                Array.Copy(dat, 0, block, 0, datLen);
                Array.Copy(ecc, 0, block, datLen, blockEccLen);
                blocks.Add(block);
            }

            var result = new List<byte>(rawCodewords);
            int maxDataLen = shortBlockLen - blockEccLen + (numShortBlocks < numBlocks ? 1 : 0);
            for (int i = 0; i < maxDataLen; i++)
            {
                for (int j = 0; j < numBlocks; j++)
                {
                    int datLen = blocks[j].Length - blockEccLen;
                    if (i < datLen)
                        result.Add(blocks[j][i]);
                }
            }
            for (int i = 0; i < blockEccLen; i++)
            {
                for (int j = 0; j < numBlocks; j++)
                {
                    int datLen = blocks[j].Length - blockEccLen;
                    result.Add(blocks[j][datLen + i]);
                }
            }
            return [.. result];
        }

        private static byte[] ReedSolomonComputeDivisor(int degree)
        {
            byte[] result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = ReedSolomonMultiply(result[j], (byte)root);
                    if (j + 1 < degree)
                        result[j] ^= result[j + 1];
                }
                root = ReedSolomonMultiply((byte)root, 0x02);
            }
            return result;
        }

        private static byte[] ReedSolomonComputeRemainder(byte[] data, byte[] divisor)
        {
            byte[] result = new byte[divisor.Length];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ result[0]);
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[^1] = 0;
                for (int i = 0; i < divisor.Length; i++)
                    result[i] ^= ReedSolomonMultiply(divisor[i], factor);
            }
            return result;
        }

        private static byte ReedSolomonMultiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int x, int y, bool isDark)
        {
            modules[y, x] = isDark;
            isFunction[y, x] = true;
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int ver)
        {
            int size = modules.GetLength(0);

            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
                SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
            }

            // 3 finder patterns
            DrawFinderPattern(modules, isFunction, 3, 3);
            DrawFinderPattern(modules, isFunction, size - 4, 3);
            DrawFinderPattern(modules, isFunction, 3, size - 4);

            // Alignment patterns
            int[] alignPos = GetAlignmentPatternPositions(ver);
            int numAlign = alignPos.Length;
            for (int i = 0; i < numAlign; i++)
            {
                for (int j = 0; j < numAlign; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == numAlign - 1) || (i == numAlign - 1 && j == 0))
                        continue;
                    DrawAlignmentPattern(modules, isFunction, alignPos[i], alignPos[j]);
                }
            }

            // Format info placeholder + dark module
            DrawFormatBits(modules, isFunction, 0);

            // Version info (v >= 7)
            if (ver >= 7)
                DrawVersion(modules, isFunction, ver);
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            int size = modules.GetLength(0);
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, x, y, dist != 2 && dist != 4);
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int mask)
        {
            int size = modules.GetLength(0);
            // ECC Level M format bits = 0 (0b00)
            int data = (0 << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++)
                SetFunctionModule(modules, isFunction, 8, i, GetBit(bits, i));
            SetFunctionModule(modules, isFunction, 8, 7, GetBit(bits, 6));
            SetFunctionModule(modules, isFunction, 8, 8, GetBit(bits, 7));
            SetFunctionModule(modules, isFunction, 7, 8, GetBit(bits, 8));
            for (int i = 9; i < 15; i++)
                SetFunctionModule(modules, isFunction, 14 - i, 8, GetBit(bits, i));

            for (int i = 0; i < 8; i++)
                SetFunctionModule(modules, isFunction, size - 1 - i, 8, GetBit(bits, i));
            for (int i = 8; i < 15; i++)
                SetFunctionModule(modules, isFunction, 8, size - 15 + i, GetBit(bits, i));
            SetFunctionModule(modules, isFunction, 8, size - 8, true); // Dark module
        }

        private static void DrawVersion(bool[,] modules, bool[,] isFunction, int ver)
        {
            int size = modules.GetLength(0);
            int rem = ver;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (ver << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool bit = GetBit(bits, i);
                int a = size - 11 + i % 3;
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, bit);
                SetFunctionModule(modules, isFunction, b, a, bit);
            }
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] data)
        {
            int size = modules.GetLength(0);
            int bitIdx = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? size - 1 - vert : vert;
                        if (!isFunction[y, x] && bitIdx < data.Length * 8)
                        {
                            modules[y, x] = GetBit(data[bitIdx >> 3], 7 - (bitIdx & 7));
                            bitIdx++;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
        {
            int size = modules.GetLength(0);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (isFunction[y, x]) continue;
                    bool invert = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0,
                        5 => x * y % 2 + x * y % 3 == 0,
                        6 => (x * y % 2 + x * y % 3) % 2 == 0,
                        7 => ((x + y) % 2 + x * y % 3) % 2 == 0,
                        _ => false
                    };
                    if (invert)
                        modules[y, x] = !modules[y, x];
                }
            }
        }

        private static int ComputePenaltyScore(bool[,] modules)
        {
            int size = modules.GetLength(0);
            int result = 0;

            // Rule 1: adjacent modules in row/col with same color
            for (int y = 0; y < size; y++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int x = 0; x < size; x++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) result += 3;
                        else if (runLen > 5) result += 1;
                    }
                    else
                    {
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
            }
            for (int x = 0; x < size; x++)
            {
                bool runColor = false;
                int runLen = 0;
                for (int y = 0; y < size; y++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) result += 3;
                        else if (runLen > 5) result += 1;
                    }
                    else
                    {
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
            }

            // Rule 2: 2x2 blocks of same color
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = modules[y, x];
                    if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                        result += 3;
                }
            }

            // Rule 4: balance of dark modules
            int dark = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (modules[y, x]) dark++;
            int total = size * size;
            int k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            if (k > 0) result += k * 10;

            return result;
        }

        private static bool GetBit(int x, int i) => ((x >> i) & 1) != 0;
    }
}
