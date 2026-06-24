using System.Text;

namespace AutoCore.Utils;

public static class PacketHexFormatter
{
    public static string FormatHex(byte[] bytes, int bytesPerLine = 16, int maxBytes = int.MaxValue)
    {
        if (bytes.Length == 0)
            return "(empty)";

        var limit = Math.Min(bytes.Length, maxBytes);
        var sb = new StringBuilder();
        for (var offset = 0; offset < limit; offset += bytesPerLine)
        {
            sb.Append($"{offset:X4}: ");
            var lineLen = Math.Min(bytesPerLine, limit - offset);
            for (var i = 0; i < bytesPerLine; ++i)
            {
                if (i < lineLen)
                    sb.Append($"{bytes[offset + i]:X2} ");
                else
                    sb.Append("   ");
            }

            sb.Append(" | ");
            for (var i = 0; i < lineLen; ++i)
            {
                var b = bytes[offset + i];
                sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            }

            sb.AppendLine();
        }

        if (limit < bytes.Length)
            sb.AppendLine($"... truncated ({limit}/{bytes.Length} bytes)");

        return sb.ToString().TrimEnd();
    }

    public static string FormatAnnotations(
        IReadOnlyList<PacketFieldAnnotation> annotations,
        byte[] bytes)
    {
        if (annotations.Count == 0)
            return "(no annotations)";

        var sb = new StringBuilder();
        foreach (var a in annotations)
        {
            var preview = a.Length > 0 && a.Offset < bytes.Length
                ? BitConverter.ToString(bytes, a.Offset, Math.Min(a.Length, bytes.Length - a.Offset)).Replace("-", " ")
                : "";
            sb.AppendLine(
                $"  @{a.Offset:X4} len={a.Length:X3} {a.Name,-28} {a.ValueHint}  [{preview}]");
        }

        return sb.ToString().TrimEnd();
    }
}

public readonly record struct PacketFieldAnnotation(
    int Offset,
    int Length,
    string Name,
    string ValueHint = "");