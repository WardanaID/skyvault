using System.Text;
using SkyVault.Core.Localization;

namespace SkyVault.Core.Services;

public enum DiagnosticLogLevel
{
    Info,
    Retry,
    Warning,
    Error
}

public sealed record DiagnosticLogEntry(
    DateTime TimestampLocal,
    DiagnosticLogLevel Level,
    string Category,
    string FileName,
    string Summary,
    string FullDetails)
{
    public string LevelTag => Level switch
    {
        DiagnosticLogLevel.Error => "ERROR",
        DiagnosticLogLevel.Warning => "WARN",
        DiagnosticLogLevel.Retry => "RETRY",
        _ => "INFO"
    };

    public string FormattedHeader =>
        $"[{TimestampLocal:yyyy-MM-dd HH:mm:ss.fff}] [{LevelTag}] [{Category}]" +
        (string.IsNullOrWhiteSpace(FileName) ? $" {Summary}" : $" ({FileName}) {Summary}");

    public string ToCopyableBlock()
    {
        if (string.IsNullOrWhiteSpace(FullDetails))
        {
            return FormattedHeader;
        }
        return $"{FormattedHeader}\n{FullDetails}";
    }
}

/// <summary>
/// Thread-safe in-memory + persistent rolling diagnostic &amp; error logger.
/// Stores full untruncated HTTP responses, retry traces, and stack traces so users can copy &amp; paste exact diagnostics.
/// </summary>
public static class AppDiagnosticsLogger
{
    private const int MaxInMemoryEntries = 400;
    private const long MaxLogFileBytes = 5 * 1024 * 1024; // 5 MB

    private static readonly object Sync = new();
    private static readonly LinkedList<DiagnosticLogEntry> Entries = new();
    private static string _logFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SkyVault",
        "Logs",
        "skyvault_diagnostics.log");

    public static string LogFilePath => _logFilePath;

    public static event Action<DiagnosticLogEntry>? EntryAdded;

    public static void ConfigureCustomLogPath(string customLogFilePath)
    {
        lock (Sync)
        {
            _logFilePath = customLogFilePath;
        }
    }

    public static void LogInfo(string category, string summary, string? fileName = null, string? details = null)
        => Append(DiagnosticLogLevel.Info, category, fileName ?? string.Empty, summary, details ?? string.Empty);

    public static void LogRetry(string category, string summary, string? fileName = null, string? details = null)
        => Append(DiagnosticLogLevel.Retry, category, fileName ?? string.Empty, summary, details ?? string.Empty);

    public static void LogWarning(string category, string summary, string? fileName = null, string? details = null)
        => Append(DiagnosticLogLevel.Warning, category, fileName ?? string.Empty, summary, details ?? string.Empty);

    public static void LogError(string category, string summary, string? fileName = null, string? details = null, Exception? ex = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(details))
        {
            sb.AppendLine(details.Trim());
        }
        if (ex is not null)
        {
            sb.AppendLine($"Exception: {ex.GetType().FullName}: {ex.Message}");
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine(ex.StackTrace);
            }
        }
        Append(DiagnosticLogLevel.Error, category, fileName ?? string.Empty, summary, sb.ToString().TrimEnd());
    }

    private static void Append(
        DiagnosticLogLevel level,
        string category,
        string fileName,
        string summary,
        string fullDetails)
    {
        var entry = new DiagnosticLogEntry(
            DateTime.Now,
            level,
            category,
            fileName,
            summary,
            fullDetails);

        lock (Sync)
        {
            Entries.AddFirst(entry);
            while (Entries.Count > MaxInMemoryEntries)
            {
                Entries.RemoveLast();
            }

            TryAppendToDisk(entry);
        }

        try
        {
            EntryAdded?.Invoke(entry);
        }
        catch
        {
        }
    }

    private static void TryAppendToDisk(DiagnosticLogEntry entry)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > MaxLogFileBytes)
            {
                string backup = _logFilePath + ".old";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(_logFilePath, backup);
            }

            string text = entry.ToCopyableBlock() + Environment.NewLine + new string('-', 72) + Environment.NewLine;
            File.AppendAllText(_logFilePath, text, Encoding.UTF8);
        }
        catch
        {
        }
    }

    public static List<DiagnosticLogEntry> GetEntries(bool errorsAndRetriesOnly = false)
    {
        lock (Sync)
        {
            return errorsAndRetriesOnly
                ? Entries.Where(e => e.Level is DiagnosticLogLevel.Error or DiagnosticLogLevel.Warning or DiagnosticLogLevel.Retry).ToList()
                : Entries.ToList();
        }
    }

    public static int GetErrorCount()
    {
        lock (Sync)
        {
            return Entries.Count(e => e.Level == DiagnosticLogLevel.Error);
        }
    }

    public static void ClearInMemory()
    {
        lock (Sync)
        {
            Entries.Clear();
        }
    }

    public static string BuildCopyableReport(bool errorsAndRetriesOnly = false, string? filterFileName = null)
    {
        var list = GetEntries(errorsAndRetriesOnly);
        if (!string.IsNullOrWhiteSpace(filterFileName))
        {
            var byFile = list.Where(e => string.Equals(e.FileName, filterFileName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byFile.Count > 0)
            {
                list = byFile;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("=== SKYVAULT DIAGNOSTIC & ERROR LOG ===");
        sb.AppendLine($"Generated : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"OS        : {Environment.OSVersion} ({(Environment.Is64BitProcess ? "x64" : "x86")})");
        sb.AppendLine($"Log File  : {_logFilePath}");
        sb.AppendLine($"Entries   : {list.Count}");
        sb.AppendLine("=======================================");
        sb.AppendLine();

        if (list.Count == 0)
        {
            sb.AppendLine(LocalizationService.Instance["DiagNoEntriesInSession"]);
            return sb.ToString();
        }

        foreach (var item in list)
        {
            sb.AppendLine(item.ToCopyableBlock());
            sb.AppendLine(new string('-', 60));
        }

        return sb.ToString();
    }
}
