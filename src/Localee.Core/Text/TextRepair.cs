using System;
using System.Collections.Generic;
using System.Text;

namespace Localee.Core.Text;

/// <summary>
/// Repairs common UTF-8 text that was decoded as Windows-1252 (mojibake such as "â€”" for "—").
/// </summary>
public static class TextRepair
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly Dictionary<char, byte> Cp1252Map = new()
    {
        ['\u20AC'] = 0x80,
        ['\u201A'] = 0x82,
        ['\u0192'] = 0x83,
        ['\u201E'] = 0x84,
        ['\u2026'] = 0x85,
        ['\u2020'] = 0x86,
        ['\u2021'] = 0x87,
        ['\u02C6'] = 0x88,
        ['\u2030'] = 0x89,
        ['\u0160'] = 0x8A,
        ['\u2039'] = 0x8B,
        ['\u0152'] = 0x8C,
        ['\u017D'] = 0x8E,
        ['\u2018'] = 0x91,
        ['\u2019'] = 0x92,
        ['\u201C'] = 0x93,
        ['\u201D'] = 0x94,
        ['\u2022'] = 0x95,
        ['\u2013'] = 0x96,
        ['\u2014'] = 0x97,
        ['\u02DC'] = 0x98,
        ['\u2122'] = 0x99,
        ['\u0161'] = 0x9A,
        ['\u203A'] = 0x9B,
        ['\u0153'] = 0x9C,
        ['\u017E'] = 0x9E,
        ['\u0178'] = 0x9F
    };

    public static string RepairMojibake(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var hasNonAscii = false;
        foreach (var c in value)
        {
            if (c > 0x7F)
            {
                hasNonAscii = true;
                break;
            }
        }

        if (!hasNonAscii)
        {
            return value;
        }

        var bytes = new byte[value.Length];
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c <= 0xFF)
            {
                bytes[i] = (byte)c;
            }
            else if (Cp1252Map.TryGetValue(c, out var mapped))
            {
                bytes[i] = mapped;
            }
            else
            {
                return value;
            }
        }

        try
        {
            var decoded = StrictUtf8.GetString(bytes);
            return string.IsNullOrEmpty(decoded) ? value : decoded;
        }
        catch (DecoderFallbackException)
        {
            return value;
        }
    }
}
