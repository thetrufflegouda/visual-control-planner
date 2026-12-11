using System.IO;

namespace VisualControlsBinder.Games;

public static partial class DiscoveredGameCatalog
{
    private static readonly EnumerationOptions DiscoveryEnumeration = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    private static readonly HashSet<string> BinaryFolders = new(StringComparer.OrdinalIgnoreCase)
        { "Binaries", "bin", "Win32", "Win64", "Windows", "x86", "x64" };
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
        { "Engine", "Plugins", "Logs", "Crashes", "Dumps", "Screenshots", "Movies", ".git", "node_modules" };
    private static readonly HashSet<string> GenericGameNames = new(StringComparer.OrdinalIgnoreCase)
        { "launcher", "start", "game", "client", "win64", "win32", "x64", "x86" };

    internal sealed record FoundCatalog(string Path, BindingFileImport File)
    {
        public IReadOnlyList<GameAction> Actions => File.Actions;
        public override string ToString() => $"{System.IO.Path.GetFileName(Path)} · {Actions.Count + File.Tables.Sum(table => table.Rows.Count)} actions\n{Path}";
    }

    internal static IReadOnlyList<FoundCatalog> FindNearExecutable(string executable, IEnumerable<string>? userFolders = null,
        bool rewiredBindingsOnly = false)
    {
        if (!Path.IsPathFullyQualified(executable) || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable))
            throw new InvalidDataException("Choose an existing game executable.");

        var (install, folders) = GameSearchFolders(executable, userFolders);
        var found = new List<FoundCatalog>();
        int bestRank = 0;
        long bytesRead = 0;
        foreach (var candidate in FindBindingFiles(folders, includeCatalogs: true).OrderByDescending(file => file.Rank)
            .ThenBy(file => file.Depth).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Take(128))
        {
            if (candidate.Rank < bestRank)
                break;
            try
            {
                long length = new FileInfo(candidate.Path).Length;
                if (length == 0 || length > MaxBytes || bytesRead + length > 128L * 1024 * 1024)
                    continue;
                bytesRead += length;
                var file = BindingFileImport.Read(candidate.Path);
                if (rewiredBindingsOnly && !file.IsRewired)
                    continue;
                if (!file.NeedsActionNames && file.Actions.Count == 0)
                    file = file with { Actions = NamedActions(file).ToArray() };
                if (file.Actions.Count == 0 && file.Tables.Count == 0 && !file.IsRewired)
                    continue;
                if (file.Actions.Count > 0 && file.Actions.All(action => action is { Map: "Custom" } && action.Name == action.Id))
                    continue; // Plain lists are supported when explicitly selected.
                // A likely filename alone is insufficient evidence for an unfamiliar table.
                if (!file.IsRewired && !file.NeedsActionNames && file.Actions.Count == 0 && !file.Tables.Any(table =>
                    table.GuessFields() is { Name.Length: > 0, Binding: not null }))
                    continue;
                bestRank = candidate.Rank;
                if (file.IsRewired || file.NeedsActionNames || file.Actions.Count == 0 || !found.Any(match => match.Actions.ToHashSet().SetEquals(file.Actions)))
                    found.Add(new FoundCatalog(candidate.Path, file));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Other candidates may contain a readable action catalog.
            }
        }
        return found.Count > 0 || rewiredBindingsOnly ? found : UnityActionCatalog.FindRewired(install, Path.GetFileNameWithoutExtension(executable))
            .Select(catalog => new FoundCatalog(catalog.Path, new BindingFileImport(RewiredBindingSlots.Expand(catalog, []).ToArray(), []))).ToArray();
    }

    private static (string InstallFolder, string[] Folders) GameSearchFolders(string executable, IEnumerable<string>? userFolders = null)
    {
        string installFolder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        while (BinaryFolders.Contains(Path.GetFileName(installFolder)) && Path.GetDirectoryName(installFolder) is { } parent)
            installFolder = parent;

        string executableName = Path.GetFileNameWithoutExtension(executable);
        int qualifier = executableName.IndexOf("-Win", StringComparison.OrdinalIgnoreCase);
        string gameName = qualifier > 0 ? executableName[..qualifier] : executableName;
        var names = new[] { gameName, Path.GetFileName(installFolder) }.Where(name => name.Length > 0 && !GenericGameNames.Contains(name))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var folders = (userFolders ?? GameSettingsFolders())
            .Where(folder => Path.IsPathFullyQualified(folder))
            .SelectMany(folder => names.Select(name => Path.Combine(folder, name)))
            .Append(installFolder);
        if (userFolders is null && UnitySettingsFolder(installFolder, executableName) is { } unitySettings)
            folders = folders.Append(unitySettings);
        return (installFolder, folders.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static string? UnitySettingsFolder(string install, string executableName)
    {
        string file = Path.Combine(install, executableName + "_Data", "app.info");
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > 4096)
                return null;
            var identity = File.ReadLines(file).Take(2).Select(line => line.Trim()).ToArray();
            return identity.Length == 2 && identity.All(part => part.Length > 0 && part is not ("." or "..") &&
                part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", identity[0], identity[1])
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? FindUnityExecutableForSettings(string sourcePath)
    {
        var settings = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
        if (settings is null || Path.GetFileName(settings) is not { Length: > 0 } product)
            return null;
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string library in GameInstallations.SteamLibraries())
        {
            string common = Path.Combine(library, "steamapps", "common");
            foreach (var folder in ReadDirectory(common).OfType<DirectoryInfo>()
                .OrderByDescending(folder => folder.Name.StartsWith(product, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var file in ReadDirectory(folder.FullName).OfType<FileInfo>()
                    .Where(file => file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                {
                    string game = Path.GetFileNameWithoutExtension(file.Name);
                    if (HasRewiredData(file.FullName) &&
                        string.Equals(UnitySettingsFolder(folder.FullName, game), settings, StringComparison.OrdinalIgnoreCase))
                        matches.Add(file.FullName);
                }
            }
        }
        return matches.Count == 1 ? matches.Single() : null;
    }

    internal static bool HasRewiredData(string? executable) => !string.IsNullOrWhiteSpace(executable) &&
        Path.GetDirectoryName(executable) is { } folder && File.Exists(Path.Combine(folder,
            Path.GetFileNameWithoutExtension(executable) + "_Data", "Managed", "Rewired_Core.dll"));

    internal static string? RewiredExecutableForSave(string path, string? candidate)
    {
        string? configured = HasRewiredData(candidate) ? candidate : null;
        if (configured is not null && string.Equals(Path.GetDirectoryName(path),
            UnitySettingsFolder(Path.GetDirectoryName(configured)!, Path.GetFileNameWithoutExtension(configured)),
            StringComparison.OrdinalIgnoreCase))
            return configured;
        return FindUnityExecutableForSettings(path) ?? configured;
    }

    private static IEnumerable<string> GameSettingsFolders()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        yield return documents;
        yield return Path.Combine(documents, "My Games");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
    }

    private static IEnumerable<(string Path, int Rank, int Depth)> FindBindingFiles(IEnumerable<string> folders,
        bool includeCatalogs = false, int maxDepth = 4)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Path, int Depth)>(folders.Select(folder => (folder, 0)));
        int entryBudget = 12_000;
        while (pending.TryDequeue(out var folder) && visited.Count < 320 && entryBudget > 0)
        {
            if (!visited.Add(folder.Path))
                continue;
            bool isDriveRoot = Path.GetDirectoryName(folder.Path) is null;
            foreach (var entry in ReadDirectory(folder.Path))
            {
                if (--entryBudget < 0)
                    yield break;
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    if (folder.Depth < maxDepth && !isDriveRoot && !SkippedFolders.Contains(entry.Name))
                        pending.Enqueue((entry.FullName, folder.Depth + 1));
                    continue;
                }
                int rank = RankBindingFile(entry.FullName, includeCatalogs);
                if (rank == 0 && includeCatalogs && folder.Depth <= 1 && LooksLikeStructuredSettings(entry.FullName))
                    rank = 1;
                if (rank > 0)
                    yield return (entry.FullName, rank, folder.Depth);
            }
        }
    }

    private static bool LooksLikeStructuredSettings(string path)
    {
        try
        {
            if (new FileInfo(path).Length is <= 0 or > MaxBytes)
                return false;
            using var file = File.OpenRead(path);
            Span<byte> prefix = stackalloc byte[256];
            var text = prefix[..file.Read(prefix)];
            if (text.StartsWith("\uFEFF"u8))
                text = text[3..];
            foreach (byte value in text)
                if (value is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                    return value is (byte)'{' or (byte)'[' or (byte)'<';
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static IReadOnlyList<FileSystemInfo> ReadDirectory(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return [];
            return new DirectoryInfo(path).EnumerateFileSystemInfos("*", DiscoveryEnumeration).Take(2_000).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static int RankBindingFile(string path, bool includeCatalogs)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".binds" or ".blk" or ".inputactions")
            return 3;
        string filename = Path.GetFileName(path);
        if (filename.Equals("Input.ini", StringComparison.OrdinalIgnoreCase) ||
            filename.Equals("DefaultInput.ini", StringComparison.OrdinalIgnoreCase) ||
            filename.Equals("project.godot", StringComparison.OrdinalIgnoreCase))
            return 2;
        bool structuredCatalog = SupportsFile(path);
        bool configFile = includeCatalogs && extension is ".cfg" or ".conf";
        if (!structuredCatalog && !configFile && !(includeCatalogs && extension is ".csv" or ".tsv" or ".txt"))
            return 0;
        string name = string.Concat(Path.GetFileNameWithoutExtension(path).Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (name.Contains("binding", StringComparison.Ordinal) || name.Contains("actionmap", StringComparison.Ordinal) ||
            name.Contains("inputaction", StringComparison.Ordinal) || name.Contains("keymap", StringComparison.Ordinal))
            return 3;
        if (name.Contains("input", StringComparison.Ordinal) || name.Contains("control", StringComparison.Ordinal) ||
            name.Contains("action", StringComparison.Ordinal) || includeCatalogs &&
                (name.Contains("command", StringComparison.Ordinal) || name.Contains("catalog", StringComparison.Ordinal)))
            return 2;
        string folder = Path.GetFileName(Path.GetDirectoryName(path)!);
        bool settingsFile = configFile && name is "settings" or "preferences" or "config";
        return folder.Equals("Input", StringComparison.OrdinalIgnoreCase) ||
            folder.Equals("Bindings", StringComparison.OrdinalIgnoreCase) ||
            folder.Equals("Config", StringComparison.OrdinalIgnoreCase) ||
            folder.Equals("Settings", StringComparison.OrdinalIgnoreCase) ||
            (includeCatalogs && structuredCatalog) || settingsFile ? 1 : 0;
    }
}
