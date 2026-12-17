using System.Globalization;

namespace WreckfestController.Service;

/// <summary>
/// An exception nothing caught ends the process; this leaves one file behind in the
/// instance's <c>crashes</c> folder first (the newest <see cref="Kept"/> are kept). Written
/// directly, not through logging, which may be what failed.
/// </summary>
internal static class CrashFile
{
    public const int Kept = 20;

    public static void Install(string directory)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(directory, e.ExceptionObject as Exception);
    }

    internal static string? Write(string directory, Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.Now;
            var path = Path.Combine(
                directory,
                $"crash-{now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}-pid{Environment.ProcessId}.txt");
            File.WriteAllText(path, string.Join(Environment.NewLine,
                $"Time:      {now.ToString("u", CultureInfo.InvariantCulture)}",
                $"Process:   {Environment.ProcessId} ({Environment.ProcessPath})",
                $"Version:   {typeof(CrashFile).Assembly.GetName().Version}",
                $"Runtime:   {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}",
                string.Empty,
                exception?.ToString() ?? "(no exception object)"));

            foreach (var old in Directory.EnumerateFiles(directory, "crash-*.txt")
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                         .Skip(Kept))
            {
                File.Delete(old);
            }

            return path;
        }
        catch
        {
            // The process is ending anyway; nothing more to do.
            return null;
        }
    }
}
