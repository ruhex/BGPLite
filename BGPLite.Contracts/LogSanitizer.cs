using System.Text;

namespace BGPLite.Contracts;

/// <summary>
/// Replaces control characters and bounds peer- or operator-supplied text before it reaches a log
/// line or an exception message (CodeQL cs/log-forging defense-in-depth).
/// </summary>
public static class LogSanitizer
{
    public static string SanitizeForLog(string? value, int maxLength = 200)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        foreach (var ch in value)
        {
            sb.Append(char.IsControl(ch) ? ' ' : ch);
            if (sb.Length >= maxLength)
            {
                sb.Append('…');
                break;
            }
        }
        return sb.ToString();
    }
}
