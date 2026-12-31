using System;
using System.Collections.Generic;
using System.Text;
using MessagePack;

namespace InkCanvasForPDF.Services.UInk;

internal class UInkFieldException : Exception { }
internal sealed class UInkDuplicateKey : UInkFieldException { }
internal sealed class UInkBudgetException : Exception { }

/// <summary>TYPE-5/6：数值字段容错读取（只接受无损转换，保留整数原型防 2^53 丢位）。</summary>
internal static class UInkNumeric
{
    private static bool Signed(byte code) => code >= 0xe0 || (code >= 0xd0 && code <= 0xd3);
    private const double U64End = 18446744073709551616d;
    private const double I64End = 9223372036854775808d;

    internal static ulong Unsigned(ref MessagePackReader r, ulong max = ulong.MaxValue)
    {
        ulong value;
        if (r.NextMessagePackType == MessagePackType.Integer)
        {
            if (Signed(r.NextCode))
            {
                long i = r.ReadInt64();
                if (i < 0) throw new UInkFieldException();
                value = (ulong)i;
            }
            else value = r.ReadUInt64();
        }
        else
        {
            double d = Floating(ref r);
            if (d < 0 || d >= U64End || Math.Truncate(d) != d) throw new UInkFieldException();
            value = (ulong)d;
        }
        return value <= max ? value : throw new UInkFieldException();
    }

    internal static int Int32(ref MessagePackReader r)
    {
        if (r.NextMessagePackType == MessagePackType.Integer && !Signed(r.NextCode))
            return (int)Unsigned(ref r, int.MaxValue);
        if (r.NextMessagePackType == MessagePackType.Integer)
        {
            long i = r.ReadInt64();
            return i >= int.MinValue && i <= int.MaxValue ? (int)i : throw new UInkFieldException();
        }
        double d = Floating(ref r);
        return d >= int.MinValue && d <= int.MaxValue && Math.Truncate(d) == d ?
            (int)d : throw new UInkFieldException();
    }

    private static double Floating(ref MessagePackReader r)
    {
        if (r.NextMessagePackType != MessagePackType.Float) throw new UInkFieldException();
        double d = r.ReadDouble();
        return double.IsFinite(d) ? d : throw new UInkFieldException();
    }

    internal static double Double(ref MessagePackReader r)
    {
        if (r.NextMessagePackType != MessagePackType.Integer) return Floating(ref r);
        if (Signed(r.NextCode))
        {
            long i = r.ReadInt64();
            double d = i;
            return d < I64End && (long)d == i ? d : throw new UInkFieldException();
        }
        ulong u = r.ReadUInt64();
        double v = u;
        return v < U64End && (ulong)v == u ? v : throw new UInkFieldException();
    }

    internal static float Single(ref MessagePackReader r)
    {
        if (r.NextCode == 0xca)
        {
            float f = r.ReadSingle();
            return float.IsFinite(f) ? f : throw new UInkFieldException();
        }
        double d = Double(ref r);
        return (double)(float)d == d ? (float)d : throw new UInkFieldException();
    }
}

/// <summary>Map 键 schema：必填键在前（RequiredMask 与字段顺序一起声明）。</summary>
internal sealed class UInkSchema
{
    internal readonly string[] Names;
    internal readonly byte[][] Keys;
    internal readonly int RequiredMask;

    internal UInkSchema(int required, string names)
    {
        Names = names.Split(' ');
        Keys = Array.ConvertAll(Names, Encoding.UTF8.GetBytes);
        RequiredMask = (1 << required) - 1;
    }

    internal int Key(ref MessagePackReader reader)
    {
        if (reader.NextMessagePackType != MessagePackType.String)
        {
            reader.Skip();
            return -1;
        }
        if (!reader.TryReadStringSpan(out var key)) return Array.IndexOf(Names, reader.ReadString());
        for (int i = 0; i < Keys.Length; i++)
            if (key.SequenceEqual(Keys[i])) return i;
        return -1;
    }
}

/// <summary>已切片的字段原始 MessagePack 值。</summary>
internal readonly struct UInkValue
{
    private readonly ReadOnlyMemory<byte> bytes;
    internal UInkValue(ReadOnlyMemory<byte> value) => bytes = value;
    internal UInkValue Suffix(int offset) => new(bytes.Slice(offset));
    internal ReadOnlySpan<byte> Span => bytes.Span;
    internal bool Present => !bytes.IsEmpty;
    internal MessagePackReader Reader() => Present ? new MessagePackReader(bytes) : throw new UInkFieldException();
    internal static UInkValue Take(ref MessagePackReader r) => new(r.ReadRaw().First);

    internal string Text()
    {
        var r = Reader();
        if (r.NextMessagePackType != MessagePackType.String) throw new UInkFieldException();
        return r.ReadString() ?? "";
    }

    internal string GuidText()
    {
        string s = Text();
        return s.Length == 36 && Guid.TryParseExact(s, "D", out _) ? s.ToLowerInvariant() : throw new UInkFieldException();
    }

    internal int Int() { var r = Reader(); return UInkNumeric.Int32(ref r); }
    internal uint UInt() { var r = Reader(); return (uint)UInkNumeric.Unsigned(ref r, uint.MaxValue); }
    internal ulong ULong() { var r = Reader(); return UInkNumeric.Unsigned(ref r); }
    internal float Float() { var r = Reader(); return UInkNumeric.Single(ref r); }
    internal double Double() { var r = Reader(); return UInkNumeric.Double(ref r); }
    internal float Positive() { float f = Float(); return f > 0 ? f : throw new UInkFieldException(); }
    internal bool Bool()
    {
        var r = Reader();
        return r.NextMessagePackType == MessagePackType.Boolean ? r.ReadBoolean() : throw new UInkFieldException();
    }

    internal float Unit(UInkReadResult result, string rule)
    {
        float f = Float();
        if (f >= 0 && f <= 1) return f;
        result.Note(rule);
        return Math.Clamp(f, 0, 1);
    }

    internal int? Enum(UInkReadResult result, int max, string rule)
    {
        if (!Present) return null;
        int i = Int();
        if (i >= 0 && i <= max) return i;
        result.Note(rule);
        return 0;
    }

    internal float[] Vector(int size)
    {
        var r = Reader();
        if (r.NextMessagePackType != MessagePackType.Array || r.ReadArrayHeader() != size)
            throw new UInkFieldException();
        var values = new float[size];
        for (int i = 0; i < size; i++) values[i] = UInkNumeric.Single(ref r);
        return values;
    }
}

/// <summary>按 schema 切分一个 Map 的全部已知字段（未知键跳过 TYPE-8；重复已知键整块无效 TYPE-7）。</summary>
internal sealed class UInkFields
{
    private readonly UInkSchema schema;
    private readonly UInkValue[] values;

    internal UInkValue this[string name] => values[Array.IndexOf(schema.Names, name)];

    internal UInkFields(UInkValue raw, UInkSchema schema, UInkReadResult result)
    {
        this.schema = schema;
        var r = raw.Reader();
        if (r.NextMessagePackType != MessagePackType.Map) throw new UInkFieldException();
        int n = r.ReadMapHeader(), seenMask = 0;
        values = new UInkValue[schema.Keys.Length];
        for (int i = 0; i < n; i++)
        {
            int key = schema.Key(ref r);
            if (key < 0) { r.Skip(); result.Note("TYPE-8", false); continue; }
            int bit = 1 << key;
            if ((seenMask & bit) != 0) throw new UInkDuplicateKey();
            seenMask |= bit;
            values[key] = i == n - 1 ? raw.Suffix((int)r.Consumed) : UInkValue.Take(ref r);
        }
        if ((seenMask & schema.RequiredMask) != schema.RequiredMask) throw new UInkFieldException();
    }

    internal string? Text(string name) => this[name].Present ? this[name].Text() : null;
    internal uint? UInt(string name) => this[name].Present ? this[name].UInt() : null;
    internal int? Int(string name) => this[name].Present ? this[name].Int() : null;
    internal float? Float(string name) => this[name].Present ? this[name].Float() : null;

    internal static Dictionary<string, string>? Strings(UInkValue raw, bool privateOnly, UInkReadResult result)
    {
        if (!raw.Present) return null;
        var r = raw.Reader();
        if (r.NextMessagePackType != MessagePackType.Map) { result.Note("TYPE-4", false); return null; }
        int n = r.ReadMapHeader(), total = 0;
        Dictionary<string, string>? map = null;
        for (int i = 0; i < n; i++)
        {
            if (r.NextMessagePackType != MessagePackType.String) { r.Skip(); r.Skip(); result.Note("TYPE-8", false); continue; }
            var keySeq = r.ReadStringSequence();
            if (keySeq is null) throw new UInkFieldException();
            var key = keySeq.Value;
            if ((privateOnly && !key.FirstSpan.StartsWith(PrivatePrefix)) ||
                r.NextMessagePackType != MessagePackType.String)
            {
                r.Skip();
                result.Note("TYPE-8", false);
                continue;
            }
            var valueSeq = r.ReadStringSequence();
            if (valueSeq is null) throw new UInkFieldException();
            var value = valueSeq.Value;
            if (key.Length > 65536 || value.Length > 65536 || total + key.Length + value.Length > (1 << 20))
            {
                result.LimitExceeded = true;
                result.Note("extra-limit");
                continue;
            }
            total += (int)(key.Length + value.Length);
            (map ??= new(StringComparer.Ordinal))[Encoding.UTF8.GetString(key.FirstSpan)] =
                Encoding.UTF8.GetString(value.FirstSpan);
        }
        return map;
    }

    private static readonly byte[] PrivatePrefix = Encoding.UTF8.GetBytes("icc:");
}
