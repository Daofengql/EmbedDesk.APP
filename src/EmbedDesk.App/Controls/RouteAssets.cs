using System.IO;

namespace EmbedDesk.App.Controls;

internal static class RouteAssets
{
    private static readonly Lazy<string> CacheDirectory = new(Extract);
    internal static string DirectoryPath => CacheDirectory.Value;

    private static string Extract()
    {
        var assembly = typeof(RouteAssets).Assembly;
        var directory = Path.Combine(AppDataPaths.RootDirectory, "RouteAssets", assembly.ManifestModule.ModuleVersionId.ToString("N"));
        Directory.CreateDirectory(directory);
        const string prefix = "RouteAssets/";
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var path = Path.GetFullPath(Path.Combine(directory, name[prefix.Length..]));
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid route asset path.");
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
            finally { File.Delete(temporary); }
        }
        foreach (var file in new[] { "index.html", "route.js", "route.css", "world.json" })
            if (!File.Exists(Path.Combine(directory, file))) throw new FileNotFoundException("Embedded route assets are missing.");
        return directory;
    }
}
