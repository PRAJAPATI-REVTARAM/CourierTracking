using System.Globalization;
using System.Text;

namespace CourierTracking.Application.Common;

/// <summary>
/// RFC 4180 CSV writer. Text cells that a spreadsheet would treat as a formula (starting with =, +, -, @, tab or CR)
/// are prefixed with an apostrophe, so exported customer data cannot inject formulas (CSV injection).
/// </summary>
public sealed class CsvBuilder
{
    private readonly StringBuilder text = new();
    private bool rowHasCells;

    public CsvBuilder Text(string? value)
    {
        value ??= "";
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return Raw(value);
    }

    public CsvBuilder Number(decimal? value) => Raw(value?.ToString(CultureInfo.InvariantCulture) ?? "");
    public CsvBuilder Number(int? value) => Raw(value?.ToString(CultureInfo.InvariantCulture) ?? "");
    public CsvBuilder Date(DateOnly? value) => Raw(value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
    public CsvBuilder DateTime(DateTime? value) => Raw(value?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "");
    public CsvBuilder Bool(bool value) => Raw(value ? "Yes" : "No");

    public CsvBuilder Row(params string?[] cells)
    {
        foreach (var cell in cells) Text(cell);
        return EndRow();
    }

    public CsvBuilder EndRow()
    {
        text.Append("\r\n");
        rowHasCells = false;
        return this;
    }

    public override string ToString() => text.ToString();

    /// <summary>UTF-8 with a byte-order mark, so Excel detects the encoding of non-ASCII names.</summary>
    public byte[] ToUtf8WithBom() => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];

    private CsvBuilder Raw(string value)
    {
        if (rowHasCells) text.Append(',');
        rowHasCells = true;
        if (value.IndexOfAny([',', '"', '\r', '\n']) >= 0)
            text.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
        else
            text.Append(value);
        return this;
    }
}
