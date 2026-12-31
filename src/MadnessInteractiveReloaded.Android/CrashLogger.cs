using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Android.Util;

namespace MIR.Android;

/// <summary>
/// Global unhandled-exception logger that writes full crash diagnostics to
/// <c>Android/data/com.studiominus.mir/files/last_crash.txt</c> (readable without ADB)
/// as well as Logcat tag <c>MIR.Crash</c>.
/// </summary>
internal static class CrashLogger
{
    private const string Tag = "MIR.Crash";

    private static readonly object writeLock = new();
    private static bool installed;
    private static string? externalCrashPath;
    private static string? internalCrashPath;
    private static volatile string cachedGpuInfo = "Not initialized yet";

    public static void SetGpuInfo(string gpuInfo)
    {
        if (!string.IsNullOrWhiteSpace(gpuInfo))
            cachedGpuInfo = gpuInfo;
    }

    public static void Install(Context context)
    {
        if (installed) return;
        installed = true;

        try
        {
            string? extDir = context.GetExternalFilesDir(null)?.AbsolutePath;
            if (!string.IsNullOrEmpty(extDir))
                externalCrashPath = Path.Combine(extDir, "last_crash.txt");
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"GetExternalFilesDir unavailable: {ex.Message}");
        }

        try
        {
            string? intDir = context.FilesDir?.AbsolutePath;
            if (!string.IsNullOrEmpty(intDir))
                internalCrashPath = Path.Combine(intDir, "last_crash.txt");
        }
        catch { }

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AndroidEnvironment.UnhandledExceptionRaiser += OnAndroidUnhandledException;

        Log.Info(Tag, $"CrashLogger installed -> {externalCrashPath ?? internalCrashPath ?? "<none>"}");
    }

    private static void OnAppDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        string details = ex != null ? ex.ToString() : (e.ExceptionObject?.ToString() ?? "<null exception object>");
        WriteCrashReport("AppDomain.UnhandledException", details, e.IsTerminating);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashReport("TaskScheduler.UnobservedTaskException", e.Exception?.ToString() ?? "<null>", isTerminating: false);
        e.SetObserved();
    }

    private static void OnAndroidUnhandledException(object? sender, RaiseThrowableEventArgs e)
    {
        WriteCrashReport("AndroidEnvironment.UnhandledExceptionRaiser", e.Exception?.ToString() ?? "<null>", isTerminating: !e.Handled);
    }

    public static void LogException(string source, Exception ex, bool isTerminating = false)
    {
        WriteCrashReport(source, ex.ToString(), isTerminating);
    }

    private static void WriteCrashReport(string source, string exceptionText, bool isTerminating)
    {
        try
        {
            var sb = new StringBuilder(2048);
            sb.AppendLine("=== MADNESS INTERACTIVE RELOADED (ANDROID) CRASH REPORT ===");
            sb.AppendLine($"Time (Local): {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff zzz}");
            sb.AppendLine($"Time (UTC):   {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z");
            sb.AppendLine($"Source:       {source}");
            sb.AppendLine($"Terminating:  {isTerminating}");
            sb.AppendLine($"Thread:       {Thread.CurrentThread.Name ?? "<unnamed>"} (ManagedId={System.Environment.CurrentManagedThreadId})");
            sb.AppendLine($"Device:       {Build.Manufacturer} {Build.Model} ({Build.Hardware})");
            sb.AppendLine($"Android:      API {(int)Build.VERSION.SdkInt} ({Build.VERSION.Release})");
            sb.AppendLine($"GPU:          {cachedGpuInfo}");
            sb.AppendLine();
            sb.AppendLine("--- Exception & Stack Trace ---");
            sb.AppendLine(exceptionText);

            string report = sb.ToString();
            Log.Error(Tag, report);

            lock (writeLock)
            {
                TryWriteFile(externalCrashPath, report);
                TryWriteFile(internalCrashPath, report);
            }
        }
        catch
        {
            // Never throw from inside a crash handler
        }
    }

    private static void TryWriteFile(string? path, string content)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, content);
        }
        catch { }
    }
}
