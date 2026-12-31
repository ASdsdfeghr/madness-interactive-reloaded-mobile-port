using System;
using Android.Util;
using Microsoft.Extensions.Logging;

namespace Walgelijk.Android;

/// <summary>
/// Forwards <see cref="Walgelijk.Game"/> and MIR <c>Logger.*</c> output directly to Android Logcat.
/// </summary>
public sealed class AndroidLogcatLogger(string tag = "MIR.Engine") : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        string msg = formatter(state, exception);
        if (exception != null && !msg.Contains(exception.Message, StringComparison.Ordinal))
            msg = $"{msg}\n{exception}";

        switch (logLevel)
        {
            case LogLevel.Critical:
            case LogLevel.Error:
                global::Android.Util.Log.Error(tag, msg);
                break;
            case LogLevel.Warning:
                global::Android.Util.Log.Warn(tag, msg);
                break;
            case LogLevel.Information:
                global::Android.Util.Log.Info(tag, msg);
                break;
            default:
                global::Android.Util.Log.Debug(tag, msg);
                break;
        }
    }
}
