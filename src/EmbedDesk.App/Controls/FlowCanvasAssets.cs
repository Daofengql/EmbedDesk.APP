using System.IO;

namespace EmbedDesk.App.Controls;

internal static class FlowCanvasAssets
{
    private static readonly Lazy<string> CacheDirectory = new(Extract);
    internal static string DirectoryPath => CacheDirectory.Value;

    private static string Extract()
    {
        var assembly = typeof(FlowCanvasAssets).Assembly;
        var directory = Path.Combine(AppDataPaths.RootDirectory, "FlowCanvasAssets", assembly.ManifestModule.ModuleVersionId.ToString("N"));
        Directory.CreateDirectory(directory);
        const string prefix = "FlowCanvasAssets/";
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var path = Path.GetFullPath(Path.Combine(directory, name[prefix.Length..]));
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid flow canvas asset path.");
            if (File.Exists(path)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var source = assembly.GetManifestResourceStream(name)!)
                using (var target = File.Create(temporary)) source.CopyTo(target);
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        if (!File.Exists(Path.Combine(directory, "index.html")))
            throw new FileNotFoundException("Embedded flow canvas assets are missing.");
        return directory;
    }
}
