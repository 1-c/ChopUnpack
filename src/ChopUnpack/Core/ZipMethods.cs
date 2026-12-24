// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;
using System.IO.Compression;

namespace ChopUnpack.Core
{
    /// <summary>The ZIP compression methods ChopUnpack can read.</summary>
    internal static class ZipMethods
    {
        public const string SupportedList = "Store (0), Deflate (8), Deflate64 (9), bzip2 (12), LZMA (14), Zstandard (93)";

        public static bool IsSupported(int method)
        {
            return method == 0 || method == 8 || method == 9 || method == 12 || method == 14 || method == 93;
        }

        public static string Name(int method)
        {
            switch (method)
            {
                case 0: return "Store";
                case 8: return "Deflate";
                case 9: return "Deflate64";
                case 12: return "bzip2";
                case 14: return "LZMA";
                case 93: return "Zstandard";
                default: return "method " + method;
            }
        }

        /// <summary>Opens a decoder over the (bounded) compressed bytes of one entry.</summary>
        public static Stream Open(ArchiveBlock b, Stream compressed)
        {
            switch (b.Method)
            {
                case 8: return new DeflateStream(compressed, CompressionMode.Decompress);
                case 9: return new InflateStream(compressed, true);
                case 12: return new Bzip2Stream(compressed);
                case 14: return new LzmaStream(compressed, b.UnpLength);
                case 93: return new ZstdStream(compressed);
                default: throw new ChopException("Unsupported ZIP compression method " + b.Method + ".");
            }
        }

        /// <summary>
        /// Works out where the compressed data of a stream-written entry ends, by reading it.
        /// Only methods whose data tells its own end can be measured.
        /// </summary>
        public static bool Measure(int method, Stream fs, long dataStart, long len, out long comp, out long unc, out uint crc)
        {
            comp = unc = 0;
            crc = 0;
            Stream s = new BoundedStream(fs, dataStart, len - dataStart);
            if (method == 8 || method == 9)
                return InflateStream.Measure(s, method == 9, out comp, out unc, out crc);
            if (method == 12)
                return Bzip2Stream.Measure(s, out comp, out unc, out crc);
            if (method == 14)
                return LzmaStream.Measure(s, out comp, out unc, out crc);
            if (method == 93)
                return ZstdStream.Measure(s, out comp, out unc, out crc);
            return false;
        }
    }
}
