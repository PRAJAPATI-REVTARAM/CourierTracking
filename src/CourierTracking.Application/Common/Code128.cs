namespace CourierTracking.Application.Common;

/// <summary>
/// Code 128 barcode encoder (ISO/IEC 15417) for printable ASCII. Uses code set B, switching to code set C for runs of
/// digits where that makes the symbol shorter, so tracking numbers such as CRX2026000001 stay compact on labels.
/// </summary>
public static class Code128
{
    private const int StartB = 104, StartC = 105, SwitchToB = 100, SwitchToC = 99, Stop = 106;

    /// <summary>Bar/space widths (in modules) for symbol values 0–106. Each starts with a bar; value 106 (stop) has 7 elements.</summary>
    private static readonly string[] Patterns =
    [
        "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312", "132212", "221213",
        "221312", "231212", "112232", "122132", "122231", "113222", "123122", "123221", "223211", "221132",
        "221231", "213212", "223112", "312131", "311222", "321122", "321221", "312212", "322112", "322211",
        "212123", "212321", "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
        "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121", "313121", "211331",
        "231131", "213113", "213311", "213131", "311123", "311321", "331121", "312113", "312311", "332111",
        "314111", "221411", "431111", "111224", "111422", "121124", "121421", "141122", "141221", "112214",
        "112412", "122114", "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
        "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112", "421211", "212141",
        "214121", "412121", "111143", "111341", "131141", "114113", "114311", "411113", "411311", "113141",
        "114131", "311141", "411131", "211412", "211214", "211232", "2331112",
    ];

    /// <summary>Symbol values including start, data, checksum and stop.</summary>
    public static IReadOnlyList<int> Encode(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (text.Any(c => c is < ' ' or > '~')) throw new ArgumentException("Code 128 labels support printable ASCII only.", nameof(text));

        var values = new List<int>();
        var i = 0;
        var inC = DigitRun(text, 0) >= 4 && (DigitRun(text, 0) % 2 == 0 || DigitRun(text, 0) >= 6);
        values.Add(inC ? StartC : StartB);

        while (i < text.Length)
        {
            var run = DigitRun(text, i);
            if (inC)
            {
                if (run >= 2) { values.Add((text[i] - '0') * 10 + (text[i + 1] - '0')); i += 2; continue; }
                values.Add(SwitchToB);
                inC = false;
                continue;
            }

            // Switching to C pays off for 4+ digits at the end of the data, or 6+ digits in the middle.
            var atEnd = i + run == text.Length;
            if (run >= 6 || (run >= 4 && atEnd))
            {
                if (run % 2 == 1) { values.Add(text[i] - ' '); i++; }
                values.Add(SwitchToC);
                inC = true;
                continue;
            }

            values.Add(text[i] - ' ');
            i++;
        }

        var checksum = values[0];
        for (var position = 1; position < values.Count; position++) checksum += values[position] * position;
        values.Add(checksum % 103);
        values.Add(Stop);
        return values;
    }

    /// <summary>Alternating bar and space widths in modules, starting with a bar. Renderers add a 10-module quiet zone on each side.</summary>
    public static IReadOnlyList<int> Widths(string text) =>
        Encode(text).SelectMany(v => Patterns[v].Select(c => c - '0')).ToList();

    private static int DigitRun(string text, int start)
    {
        var end = start;
        while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
        return end - start;
    }
}
