using System;
using System.Reflection;
using Android.Util;

namespace MIR.Android;

/// <summary>
/// On Android, <see cref="Assembly.GetEntryAssembly"/> returns <c>null</c> because execution starts
/// from the Java Activity rather than a .NET Main() entry point.
/// .NET 9's Android <c>System.Private.CoreLib</c> exposes <c>Assembly.SetEntryAssembly(Assembly)</c>
/// (backed by <c>s_overriddenEntryAssembly</c>), which cleanly overrides <see cref="Assembly.GetEntryAssembly"/>.
/// </summary>
internal static class EntryAssemblyPatch
{
    public static void EnsureEntryAssembly(Assembly appAssembly)
    {
        if (Assembly.GetEntryAssembly() != null)
            return;

        try
        {
            var setMethod = typeof(Assembly).GetMethod(
                "SetEntryAssembly",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: [typeof(Assembly)],
                modifiers: null);

            if (setMethod != null)
            {
                setMethod.Invoke(null, [appAssembly]);
            }
            else
            {
                var field = typeof(Assembly).GetField(
                    "s_overriddenEntryAssembly",
                    BindingFlags.NonPublic | BindingFlags.Static);
                field?.SetValue(null, appAssembly);
            }

            Log.Info("MIR.Android", $"Entry assembly is now: {Assembly.GetEntryAssembly()?.GetName().Name ?? "<null>"}");
        }
        catch (Exception ex)
        {
            Log.Error("MIR.Android", $"Failed to set entry assembly: {ex}");
        }
    }
}
