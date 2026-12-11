using System;
using System.Runtime.CompilerServices;
using VRage.Utils;

namespace Shared.Logging;

public class PluginLogger : LogFormatter, IPluginLogger
{
    public PluginLogger(string pluginName)
        : base($"{pluginName}: ") { }

    // The game's log writes every severity, so debug and trace lines would reach every player's
    // log. They are written only in DEBUG builds or with SE_PERFORMANCE_DEBUG_LOG set.
#if DEBUG
    private static readonly bool DebugLog = true;
#else
    private static readonly bool DebugLog =
        Environment.GetEnvironmentVariable("SE_PERFORMANCE_DEBUG_LOG") != null;
#endif

    public bool IsTraceEnabled => DebugLog && MyLog.Default.LogEnabled;
    public bool IsDebugEnabled => DebugLog && MyLog.Default.LogEnabled;
    public bool IsInfoEnabled => MyLog.Default.LogEnabled;
    public bool IsWarningEnabled => MyLog.Default.LogEnabled;
    public bool IsErrorEnabled => MyLog.Default.LogEnabled;
    public bool IsCriticalEnabled => MyLog.Default.LogEnabled;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Trace(Exception ex, string message, params object[] data)
    {
        if (!IsTraceEnabled)
            return;

        // Keen does not have a Trace log level, using Debug instead
        MyLog.Default.Log(MyLogSeverity.Debug, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Debug(Exception ex, string message, params object[] data)
    {
        if (!IsDebugEnabled)
            return;

        MyLog.Default.Log(MyLogSeverity.Debug, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Info(Exception ex, string message, params object[] data)
    {
        if (!IsInfoEnabled)
            return;

        MyLog.Default.Log(MyLogSeverity.Info, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Warning(Exception ex, string message, params object[] data)
    {
        if (!IsWarningEnabled)
            return;

        MyLog.Default.Log(MyLogSeverity.Warning, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(Exception ex, string message, params object[] data)
    {
        if (!IsErrorEnabled)
            return;

        MyLog.Default.Log(MyLogSeverity.Error, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Critical(Exception ex, string message, params object[] data)
    {
        if (!IsCriticalEnabled)
            return;

        MyLog.Default.Log(MyLogSeverity.Critical, "{0}", Format(ex, message, data));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Trace(string message, params object[] data)
    {
        Trace(null, message, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Debug(string message, params object[] data)
    {
        Debug(null, message, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Info(string message, params object[] data)
    {
        Info(null, message, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Warning(string message, params object[] data)
    {
        Warning(null, message, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, params object[] data)
    {
        Error(null, message, data);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Critical(string message, params object[] data)
    {
        Critical(null, message, data);
    }
}
