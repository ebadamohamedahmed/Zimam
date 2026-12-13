using System.Text;

namespace Zimam.Driver.EvertzQuartz;

/// <summary>
/// Reads router layout and names from an Evertz/Quartz WinSetup .qrs file
/// (MFC CArchive binary). Only reads the first frame, its first level name,
/// and the CSource / CDestination name tables. Read-only: the .qrs is never changed.
///
/// Each source/destination record starts with three length-prefixed strings
/// (full name, 4-char panel name, 8-char panel name) followed by a fixed-size
/// binary block. The block size differs between record types and WinSetup
/// versions, so it is measured from the first record.
/// </summary>
public static class QrsImporter
{
    public record QrsResult(string? FrameModel, string? LevelName, List<string> Sources, List<string> Destinations);

    public static QrsResult Parse(byte[] data)
    {
        var frame = ReadAfterMarker(data, "CFrame", skip: 4);
        var level = ReadAfterMarker(data, "CLevel", skip: 0);

        int srcStart = IndexOf(data, "CSource");
        int dstStart = IndexOf(data, "CDestination");
        int panelStart = IndexOf(data, "CPanel");
        int tableStart = IndexOf(data, "CDataTable");

        if (srcStart < 0 || dstStart < 0)
            throw new InvalidDataException("Not a WinSetup router file: CSource/CDestination tables not found.");

        int srcEnd = dstStart;
        int dstEnd = panelStart > dstStart ? panelStart : (tableStart > dstStart ? tableStart : data.Length);

        var sources = ReadRecords(data, srcStart + "CSource".Length, srcEnd);
        var dests = ReadRecords(data, dstStart + "CDestination".Length, dstEnd);

        if (sources.Count == 0 && dests.Count == 0)
            throw new InvalidDataException("No source or destination names could be read from this file.");

        return new QrsResult(frame, level, sources, dests);
    }

    private static List<string> ReadRecords(byte[] d, int start, int end)
    {
        var names = new List<string>();
        int i = start;
        int? fixedLen = null;

        while (i < end && names.Count < QuartzRouterConfig.MaxSize)
        {
            if (!TryReadTriple(d, i, end, out var name, out var after)) break;
            names.Add(name);

            fixedLen ??= MeasureFixedBlock(d, after, end);
            if (fixedLen is null) break; // single record only
            i = after + fixedLen.Value;
        }
        return names;
    }

    private static int? MeasureFixedBlock(byte[] d, int from, int end)
    {
        for (int k = from + 1; k < end; k++)
        {
            if (TryReadTriple(d, k, end, out var name, out _) && name.Length > 1 && !name.Contains('\r'))
                return k - from;
        }
        return null;
    }

    private static bool TryReadTriple(byte[] d, int i, int end, out string name, out int after)
    {
        name = string.Empty;
        after = i;
        if (!TryReadCString(d, i, end, out var a, out var j)) return false;
        if (!TryReadCString(d, j, end, out _, out j)) return false;
        if (!TryReadCString(d, j, end, out _, out j)) return false;
        name = a.Trim();
        after = j;
        return name.Length > 0;
    }

    private static bool TryReadCString(byte[] d, int i, int end, out string value, out int next)
    {
        value = string.Empty;
        next = i;
        if (i >= end) return false;
        int len = d[i];
        if (len == 0 || len == 0xFF || i + 1 + len > end) return false;
        for (int k = i + 1; k <= i + len; k++)
        {
            byte c = d[k];
            bool ok = (c >= 32 && c < 127) || c == 9 || c == 10 || c == 13;
            if (!ok) return false;
        }
        value = Encoding.ASCII.GetString(d, i + 1, len);
        next = i + 1 + len;
        return true;
    }

    private static string? ReadAfterMarker(byte[] d, string marker, int skip)
    {
        int p = IndexOf(d, marker);
        if (p < 0) return null;
        int i = p + marker.Length + skip;
        return TryReadCString(d, i, d.Length, out var v, out _) ? v.Trim() : null;
    }

    private static int IndexOf(byte[] d, string marker)
    {
        var m = Encoding.ASCII.GetBytes(marker);
        return d.AsSpan().IndexOf(m);
    }
}
