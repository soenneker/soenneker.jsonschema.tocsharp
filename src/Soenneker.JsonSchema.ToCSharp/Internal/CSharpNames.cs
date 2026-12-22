using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Soenneker.Utils.Json;

namespace Soenneker.JsonSchema.ToCSharp.Internal;

internal static class CSharpNames
{
    private static readonly HashSet<string> _keywords = new(("abstract as base bool break byte case catch char checked class const continue decimal default " +
        "delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long " +
        "namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static " +
        "string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while record required file").Split(' '), StringComparer.Ordinal);

    internal static void Validate(string name, string parameter, bool allowDots = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, parameter);
        ReadOnlySpan<char> remaining = name;
        var keywords = _keywords.GetAlternateLookup<ReadOnlySpan<char>>();
        while (true)
        {
            int dot = allowDots ? remaining.IndexOf('.') : -1;
            ReadOnlySpan<char> part = dot < 0 ? remaining : remaining[..dot];
            if (part.IsEmpty || char.IsAsciiDigit(part[0]) || !IsIdentifierText(part) || keywords.Contains(part))
                throw new ArgumentException($"'{name}' is not a supported C# identifier.", parameter);

            if (dot < 0)
                return;
            remaining = remaining[(dot + 1)..];
        }
    }

    private static bool IsIdentifierText(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        return true;
    }

    private static readonly SearchValues<char> _lettersAndDigits =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    internal static string Identifier(string value)
    {
        if (value.Length > 0 && char.IsAsciiLetterUpper(value[0]) && value.AsSpan().IndexOfAnyExcept(_lettersAndDigits) < 0)
            return value;

        int capacity = value.Length + 1;
        char[]? rented = null;
        Span<char> result = capacity <= 256 ? stackalloc char[capacity] : (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            int written = 0;
            bool upper = true;
            foreach (char c in value)
            {
                if (!char.IsAsciiLetterOrDigit(c)) { upper = true; continue; }
                if (written == 0 && char.IsAsciiDigit(c)) result[written++] = '_';
                result[written++] = upper ? char.ToUpperInvariant(c) : c;
                upper = false;
            }
            return written == 0 ? "Value" : new string(result[..written]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    internal static string Unique(string suggestion, HashSet<string> used)
    {
        string name = Identifier(suggestion);
        string candidate = name;
        for (int i = 2; !used.Add(candidate); i++) candidate = name + i;
        return candidate;
    }

    internal static string Literal(string value) =>
        value.AsSpan().IndexOfAnyExcept(_lettersAndDigits) < 0 ? string.Concat("\"", value, "\"") : JsonUtil.Serialize(value, GeneratorJsonContext.Default.String);

    private static readonly SearchValues<char> _xmlSpecial =
        SearchValues.Create("&<>\"'\r\n");

    internal static string Xml(string value)
    {
        int first = value.AsSpan().IndexOfAny(_xmlSpecial);
        if (first < 0)
            return value;

        var builder = new DefaultInterpolatedStringHandler(value.Length, 0, null, stackalloc char[256]);
        ReadOnlySpan<char> remaining = value;
        do
        {
            builder.AppendFormatted(remaining[..first]);
            builder.AppendLiteral(remaining[first] switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                _ => " "
            });
            remaining = remaining[(first + 1)..];
            first = remaining.IndexOfAny(_xmlSpecial);
        } while (first >= 0);

        builder.AppendFormatted(remaining);
        return builder.ToStringAndClear();
    }
}
