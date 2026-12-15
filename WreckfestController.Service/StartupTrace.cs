using System.Globalization;
using WreckfestController.Service.Instances;

namespace WreckfestController.Service;

/// <summary>
/// The service's start, step by step, in <c>%ProgramData%\WreckfestController\service-start.log</c>
/// (started afresh past 1 MB). Written from the first line of Main, before the process knows
/// its instance, so there is no instance folder to log to yet, and a service has no console.
/// Every line carries the process id, so several instances starting at once can be told apart.
/// </summary>
internal static class StartupTrace
{
    public const long MaxBytes = 1024 * 1024;

    private static readonly Lock Gate = new();

    public static string FilePath { get; set; } = Path.Combine(InstanceLocation.DefaultRoot, "service-start.log");

    /// <summary>Off when started by hand: the console shows the start then.</summary>
    public static bool Enabled { get; set; } = true;

    public static void Write(string message)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                {
                    File.Delete(FilePath);
                }

                File.AppendAllText(FilePath,
                    $"{DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} " +
                    $"pid {Environment.ProcessId}: {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Tracing must never be why the service does not start.
        }
    }

    public static void Fail(Exception exception) =>
        Write("FAILED: " + (exception is InstanceResolutionException ? exception.Message : exception.ToString()));
}
