namespace BGPLite.Providers;

/// <summary>Delegates to the shared <see cref="BGPLite.Contracts.LogSanitizer"/>.</summary>
internal static class LogSanitizer
{
    public static string SanitizeForLog(string? value) =>
        BGPLite.Contracts.LogSanitizer.SanitizeForLog(value);
}
