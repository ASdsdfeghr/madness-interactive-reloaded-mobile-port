using System;
using System.IO;
using Android.Content;
using Android.Content.Res;
using Android.Util;

namespace MIR.Android;

/// <summary>
/// Extracts bundled APK assets (<c>Assets/resources/**</c>, including <c>base.waa</c>)
/// into Android's writable <see cref="Context.FilesDir"/> so MIR's relative file paths
/// (<c>resources/*.waa</c>, <c>Resources.BasePath = "resources"</c>) work unchanged.
/// </summary>
internal static class AssetBootstrapper
{
    private const string Tag = "MIR.Assets";
    private const string StampFileName = ".mir_assets_version";
    private const string CurrentStamp = "0.51.1-android-1";

    public static string PrepareFilesDirectory(Context context)
    {
        string filesDir = context.FilesDir?.AbsolutePath
            ?? throw new InvalidOperationException("Android Context.FilesDir is null.");

        string stampPath = Path.Combine(filesDir, StampFileName);
        string resourcesDir = Path.Combine(filesDir, "resources");

        bool needsExtract = !Directory.Exists(resourcesDir)
            || !File.Exists(stampPath)
            || File.ReadAllText(stampPath).Trim() != CurrentStamp;

        if (needsExtract)
        {
            Log.Info(Tag, $"Extracting bundled resources into {filesDir}...");
            var assetManager = context.Assets ?? throw new InvalidOperationException("Android AssetManager is null.");
            CopyAssetTree(assetManager, "resources", resourcesDir);

            // Copy NOTICE.txt if bundled
            TryCopySingleAsset(assetManager, "NOTICE.txt", Path.Combine(filesDir, "NOTICE.txt"));

            File.WriteAllText(stampPath, CurrentStamp);
            Log.Info(Tag, "Resource extraction complete.");
        }

        return filesDir;
    }

    private static void CopyAssetTree(AssetManager assets, string assetPath, string targetDir)
    {
        string[]? entries = assets.List(assetPath);
        if (entries == null || entries.Length == 0)
        {
            // Leaf file
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
            using var input = assets.Open(assetPath);
            using var output = File.Create(targetDir);
            input.CopyTo(output);
            return;
        }

        Directory.CreateDirectory(targetDir);
        foreach (string entry in entries)
        {
            string childAsset = string.IsNullOrEmpty(assetPath) ? entry : $"{assetPath}/{entry}";
            string childTarget = Path.Combine(targetDir, entry);
            CopyAssetTree(assets, childAsset, childTarget);
        }
    }

    private static void TryCopySingleAsset(AssetManager assets, string assetPath, string destPath)
    {
        try
        {
            using var input = assets.Open(assetPath);
            using var output = File.Create(destPath);
            input.CopyTo(output);
        }
        catch
        {
            // Optional asset
        }
    }
}
