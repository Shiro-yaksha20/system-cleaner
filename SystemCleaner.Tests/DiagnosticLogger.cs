namespace SystemCleaner.App.Services;

/// <summary>Stands in for the app's log, so that tests which cause errors do not write to the real one.</summary>
internal static class DiagnosticLogger
{
    public static void Log(Exception exception, string context)
    {
    }
}
