using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace nokandro
{
    public static partial class NostrContentFormatter
    {
        public const string ReactionLabel = "[reaction]";
        public const string PictureLabel = "[picture]";
        public const string MovieLabel = "[movie]";
        public const string UrlLabel = "[URL]";
        public const string MentionLabel = "[mention]";
        public const string QuoteLabel = "[quote]";

        private const string LegacyReactionLabel = "[リアクション]";

        private static readonly string[] ImageExtensions =
        [
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".svg", ".heic", ".tiff", ".ico", ".apng"
        ];

        private static readonly string[] VideoExtensions =
        [
            ".mp4", ".mov", ".webm", ".mkv", ".avi", ".flv", ".mpeg", ".mpg", ".3gp", ".ogg", ".ogv", ".m4v", ".ts", ".m2ts", ".wmv"
        ];

        public static string FormatReactionForDisplay(string? rawContent)
        {
            var trimmed = (rawContent ?? string.Empty).Trim();
            if (trimmed.StartsWith(ReactionLabel, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (trimmed.StartsWith(LegacyReactionLabel, StringComparison.Ordinal))
            {
                return ReactionLabel + trimmed[LegacyReactionLabel.Length..];
            }

            var isPlusOrEmpty = string.IsNullOrEmpty(trimmed) || trimmed == "+";
            return isPlusOrEmpty ? $"{ReactionLabel} ★" : $"{ReactionLabel} {trimmed}";
        }

        public static string FormatReactionForSpeech(string? rawContent)
        {
            var trimmed = (rawContent ?? string.Empty).Trim();
            if (trimmed.StartsWith(ReactionLabel, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (trimmed.StartsWith(LegacyReactionLabel, StringComparison.Ordinal))
            {
                return ReactionLabel + trimmed[LegacyReactionLabel.Length..];
            }

            var isPlusOrEmpty = string.IsNullOrEmpty(trimmed) || trimmed == "+";
            return isPlusOrEmpty ? ReactionLabel : $"{ReactionLabel} {trimmed}";
        }

        public static string FormatForSpeech(
            string? input,
            int kind,
            Func<string, string?>? resolvePetname,
            int truncateLen,
            string truncateEllipsis)
        {
            var text = kind == 7
                ? FormatReactionForSpeech(input)
                : (input ?? string.Empty);

            if (string.IsNullOrEmpty(text)) return text;

            text = ExpandSexyGyouzaForSpeech(text);
            text = ReplaceUrls(text, useHostForOtherUrls: false);
            text = ReplaceNostrReferences(text, resolvePetname);

            if (truncateLen > 0 && text.Length > truncateLen)
            {
                return string.Concat(text.AsSpan(0, truncateLen), truncateEllipsis ?? string.Empty);
            }
            return text;
        }

        public static string FormatForAppDisplay(
            string? input,
            int kind,
            Func<string, string?>? resolvePetname,
            int truncateLen,
            string truncateEllipsis)
        {
            var text = kind == 7
                ? FormatReactionForDisplay(input)
                : (input ?? string.Empty);

            if (string.IsNullOrEmpty(text)) return text;

            text = ReplaceUrls(text, useHostForOtherUrls: false);
            text = ReplaceNostrReferences(text, resolvePetname);

            if (truncateLen > 0 && text.Length > truncateLen)
            {
                return string.Concat(text.AsSpan(0, truncateLen), truncateEllipsis ?? string.Empty);
            }
            return text;
        }

        public static string FormatForWidget(
            string? input,
            int kind,
            Func<string, string?>? resolvePetname)
        {
            var text = kind == 7
                ? FormatReactionForDisplay(input)
                : (input ?? string.Empty);

            if (string.IsNullOrEmpty(text)) return string.Empty;

            text = ReplaceUrls(text, useHostForOtherUrls: true);
            text = ReplaceNostrReferences(text, resolvePetname);
            return text;
        }

        private static string ReplaceUrls(string input, bool useHostForOtherUrls)
        {
            return UrlRegex().Replace(input, match =>
            {
                var url = match.Value ?? string.Empty;
                var checkUrl = url.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? "http://" + url
                    : url;

                Uri? parsedUri = null;
                try
                {
                    if (Uri.TryCreate(checkUrl, UriKind.Absolute, out var uri))
                    {
                        parsedUri = uri;
                        var ext = Path.GetExtension(uri.LocalPath ?? string.Empty);
                        if (!string.IsNullOrEmpty(ext))
                        {
                            ext = ext.ToLowerInvariant();
                            if (Array.IndexOf(ImageExtensions, ext) >= 0) return PictureLabel;
                            if (Array.IndexOf(VideoExtensions, ext) >= 0) return MovieLabel;
                        }
                    }
                }
                catch { }

                try
                {
                    if (ImageExtensionRegex().IsMatch(url)) return PictureLabel;
                    if (VideoExtensionRegex().IsMatch(url)) return MovieLabel;
                }
                catch { }

                if (useHostForOtherUrls && parsedUri != null && !string.IsNullOrWhiteSpace(parsedUri.Host))
                {
                    return $"[{parsedUri.Host}]";
                }

                return UrlLabel;
            });
        }

        private static string ReplaceNostrReferences(string input, Func<string, string?>? resolvePetname)
        {
            var replaced = input;
            try
            {
                replaced = NpubNprofileRegex().Replace(replaced, match =>
                {
                    if (resolvePetname != null)
                    {
                        var pubkeyHex = NostrKeyDecoder.DecodePubkeyFromNostrEntity(match.Value);
                        if (!string.IsNullOrEmpty(pubkeyHex))
                        {
                            var petname = resolvePetname(pubkeyHex);
                            if (!string.IsNullOrWhiteSpace(petname))
                            {
                                return "@" + petname.Trim();
                            }
                        }
                    }
                    return MentionLabel;
                });
                replaced = NeventNoteNaddrRegex().Replace(replaced, QuoteLabel);
            }
            catch { }
            return replaced;
        }

        public static string ExpandSexyGyouzaForSpeech(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (!text.Contains('\uDB40')) return text;

            var sb = new StringBuilder(text.Length + 32);
            var tagBytes = new List<byte>();

            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsSurrogatePair(text, i))
                {
                    int cp = char.ConvertToUtf32(text, i);
                    if (cp >= 0xE0100 && cp <= 0xE01EF)
                    {
                        tagBytes.Add((byte)(cp - 0xE00F0));
                        i++; // skip low surrogate
                        continue;
                    }
                }

                if (tagBytes.Count > 0)
                {
                    FlushSexyGyouzaBytes(sb, tagBytes);
                }

                sb.Append(text[i]);
            }

            if (tagBytes.Count > 0)
            {
                FlushSexyGyouzaBytes(sb, tagBytes);
            }

            return sb.ToString();
        }

        private static void FlushSexyGyouzaBytes(StringBuilder sb, List<byte> tagBytes)
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(tagBytes.ToArray());
                if (!string.IsNullOrWhiteSpace(decoded))
                {
                    sb.Append(' ').Append(decoded.Trim()).Append(' ');
                }
            }
            catch { }
            tagBytes.Clear();
        }

        [GeneratedRegex("(https?://\\S+|www\\.\\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ja-JP")]
        private static partial Regex UrlRegex();

        [GeneratedRegex("\\.(jpg|jpeg|png|gif|webp|bmp|svg|heic|tiff|ico|apng)(?:[?#]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ja-JP")]
        private static partial Regex ImageExtensionRegex();

        [GeneratedRegex("\\.(mp4|mov|webm|mkv|avi|flv|mpeg|mpg|3gp|ogg|ogv|m4v|ts|m2ts|wmv)(?:[?#]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ja-JP")]
        private static partial Regex VideoExtensionRegex();

        [GeneratedRegex("(?<![a-zA-Z0-9])nostr:(?:npub1|nprofile1)[0-9a-zA-Z]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ja-JP")]
        private static partial Regex NpubNprofileRegex();

        [GeneratedRegex("(?<![a-zA-Z0-9])nostr:(?:nevent1|note1|naddr1)[0-9a-zA-Z]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ja-JP")]
        private static partial Regex NeventNoteNaddrRegex();
    }
}
