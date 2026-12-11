using System.Globalization;
using System.IO;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace VisualControlsBinder.Games;

internal static class UnityActionCatalog
{
    internal sealed record Player(int Id, string Name);
    internal sealed record RawInputElements(IReadOnlyDictionary<int, int> Axes, IReadOnlyDictionary<int, int> Buttons);
    internal sealed record Catalog(string Path, IReadOnlyList<GameAction> Actions, IReadOnlyList<Player> Players, RawInputElements? RawInput)
    {
        public IReadOnlyDictionary<int, RewiredActionLabels> Labels { get; init; } = new Dictionary<int, RewiredActionLabels>();
    }

    private const long MaxAssetBytes = 8L * 1024 * 1024 * 1024;
    private static readonly EnumerationOptions SearchOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        RecurseSubdirectories = true,
        MaxRecursionDepth = 6
    };

    public static IEnumerable<Catalog> FindRewired(string installFolder, string? executableName)
    {
        var preferred = Path.Combine(installFolder, executableName + "_Data");
        var folders = Directory.Exists(preferred) ? [preferred] : Directory.GetDirectories(installFolder, "*_Data");
        foreach (string folder in folders.Take(8))
        {
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
                !File.Exists(Path.Combine(folder, "Managed", "Rewired_Core.dll")))
                continue;
            var streaming = Path.Combine(folder, "StreamingAssets");
            var bundles = Directory.Exists(streaming) ? Directory.EnumerateFiles(streaming, "*.bundle", SearchOptions)
                .Take(200).OrderBy(path => Path.GetFileName(path).Contains("core", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(path => new FileInfo(path).Length) : Enumerable.Empty<string>();
            foreach (string file in Directory.EnumerateFiles(folder, "*.assets").Concat(bundles).Take(48))
            {
                var catalog = ReadRewired(file);
                if (catalog.Actions.Count != 0)
                    yield return catalog;
            }
        }
    }

    private static Catalog ReadRewired(string path)
    {
        var manager = new AssetsManager();
        var result = new HashSet<GameAction>();
        var players = new HashSet<Player>();
        var labels = new Dictionary<int, RewiredActionLabels>();
        RawInputElements? elements = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 32 or > MaxAssetBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return Complete();
            if (!path.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
            {
                var file = manager.LoadAssetsFile(path, loadDeps: false);
                ReadAsset(file);
                return Complete();
            }

            // LZ4 UnityFS bundles allow reading just the blocks that contain matching objects.
            var bundle = manager.LoadBundleFile(path, unpackIfPacked: info.Length <= 64L * 1024 * 1024);
            if (bundle.file.DataIsCompressed)
                return Complete();
            for (int i = 0; i < bundle.file.BlockAndDirInfo.DirectoryInfos.Count && i < 64; i++)
            {
                if (!bundle.file.IsAssetsFile(i))
                    continue;
                var file = manager.LoadAssetsFileFromBundle(bundle, i, loadDeps: false);
                ReadAsset(file);
            }
            return Complete();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or ArgumentException or IndexOutOfRangeException or KeyNotFoundException or OverflowException)
        {
            return Complete();
        }
        finally
        {
            manager.UnloadAllAssetsFiles();
            manager.UnloadAllBundleFiles();
        }

        Catalog Complete() => new(path, result.ToArray(), players.ToArray(), elements) { Labels = labels };

        void ReadAsset(AssetsFileInstance file)
        {
            result.UnionWith(ReadActions(manager, file, players, labels));
            if (result.Count > 0 && elements is null)
                elements = ReadRawInputElements(manager, file);
        }
    }

    private static IEnumerable<GameAction> ReadActions(AssetsManager manager, AssetsFileInstance file, HashSet<Player> players,
        Dictionary<int, RewiredActionLabels> labels)
    {
        if (!file.file.Metadata.TypeTreeEnabled)
            yield break;
        foreach (var info in file.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
        {
            if (info.ByteSize is < 64 or > 1024 * 1024)
                continue;
            var template = manager.GetTemplateBaseField(file, info);
            if (template?.Children.FirstOrDefault(field => field.Name == "_userData")?.Children is not { } fields ||
                !fields.Any(field => field.Name == "actionCategories") || !fields.Any(field => field.Name == "actions") ||
                !fields.Any(field => field.Name == "inputBehaviors"))
                continue;
            var data = manager.GetBaseField(file, info)["_userData"];
            if (data["actions.Array"] is not { IsDummy: false, Children.Count: > 0 and <= 20_000 } rows ||
                data["actionCategories.Array"] is not { IsDummy: false } categories)
                continue;
            if (data["players.Array"] is { IsDummy: false } playerList)
                foreach (var player in playerList.Children.Where(row => HasFields(row, "_id", "_name")))
                    if (player["_id"].AsInt is >= 0 and < 9999999 && player["_name"].AsString is { Length: > 0 and <= 128 } name &&
                        !name.Contains('|') && !name.Any(char.IsControl))
                        players.Add(new Player(player["_id"].AsInt, name));
            var categoryNames = categories.Children.Where(row => HasFields(row, "_id", "_name"))
                .GroupBy(row => row["_id"].AsInt).ToDictionary(group => group.Key, group => group.First()["_name"].AsString);
            var mapCategories = data["mapCategories.Array"] is { IsDummy: false } maps
                ? maps.Children.Where(row => HasFields(row, "_id", "_name")).GroupBy(row => row["_name"].AsString, StringComparer.Ordinal)
                    .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single()["_id"].AsInt, StringComparer.Ordinal)
                : new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var action in rows.Children.Where(row => HasFields(row, "_id", "_name", "_type", "_categoryId")))
            {
                string name = action["_name"].AsString;
                if (name.Length is 0 or > 256 || name.Any(char.IsControl))
                    continue;
                var descriptive = action["_descriptiveName"];
                string label = descriptive.IsDummy ? "" : descriptive.AsString;
                if (label.Length == 0 || label == name && name.Contains('_'))
                    label = ReadableName(name, categoryNames.GetValueOrDefault(action["_categoryId"].AsInt, ""));
                string category = categoryNames.GetValueOrDefault(action["_categoryId"].AsInt, "Controls");
                int id = action["_id"].AsInt;
                if (id >= 0 && label.Length is > 0 and <= 256 && !label.Any(char.IsControl))
                {
                    var assignable = action["_userAssignable"];
                    var positive = action["_positiveDescriptiveName"];
                    var negative = action["_negativeDescriptiveName"];
                    labels.TryAdd(id, new(assignable.IsDummy || assignable.AsBool,
                        positive.IsDummy ? "" : positive.AsString, negative.IsDummy ? "" : negative.AsString));
                    yield return new GameAction("Rewired", id.ToString(CultureInfo.InvariantCulture), category, "", label,
                        action["_type"].AsInt == 0)
                    {
                        Rewired = mapCategories.TryGetValue(category, out int map) ? new RewiredActionAddress(id, map) : null
                    };
                }
            }
        }
    }

    private static RawInputElements? ReadRawInputElements(AssetsManager manager, AssetsFileInstance file)
    {
        foreach (var info in file.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
        {
            if (info.ByteSize is < 40 or > 64 * 1024 || manager.GetTemplateBaseField(file, info)?.Children
                .Any(field => field.Name == "defaultHardwareJoystickMap") != true)
                continue;
            var pointer = manager.GetBaseField(file, info)["defaultHardwareJoystickMap"];
            if (!HasFields(pointer, "m_FileID", "m_PathID") || pointer["m_FileID"].AsInt != 0 ||
                file.file.GetAssetInfo(pointer["m_PathID"].AsLong) is not { } definition || definition.ByteSize > 2 * 1024 * 1024)
                continue;
            var raw = manager.GetBaseField(file, definition)["rawInput.elements"];
            if (raw["axes.Array"] is not { IsDummy: false } axes || raw["buttons.Array"] is not { IsDummy: false } buttons)
                continue;
            var axisIds = axes.Children.Where(row => HasFields(row, "sourceAxis", "sourceType", "elementIdentifier")
                    && row["sourceType"].AsInt == 1)
                .Select(row => (Usage: row["sourceAxis"].AsInt, Element: row["elementIdentifier"].AsInt,
                    Other: row["sourceOtherAxis"].IsDummy ? -1 : row["sourceOtherAxis"].AsInt))
                .Where(axis => axis.Usage is >= 1 and <= 7 || axis is { Usage: 1000, Other: 0 })
                .Select(axis => (Output: axis.Usage == 1000 ? 8 : axis.Usage, axis.Element));
            var buttonIds = buttons.Children.Where(row => HasFields(row, "sourceType", "sourceButton", "elementIdentifier") &&
                    row["sourceType"].AsInt == 0)
                .Select(row => (Output: row["sourceButton"].AsInt + 1, Element: row["elementIdentifier"].AsInt));
            return new RawInputElements(UniqueElements(axisIds), UniqueElements(buttonIds));
        }
        return null;
    }

    private static Dictionary<int, int> UniqueElements(IEnumerable<(int Output, int Element)> controls) =>
        controls.Where(control => control.Output > 0 && control.Element >= 0).GroupBy(control => control.Output)
            .Where(group => group.Select(control => control.Element).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().Element);

    private static bool HasFields(AssetTypeValueField row, params string[] names) => names.All(name => !row[name].IsDummy);

    private static string ReadableName(string name, string category)
    {
        int separator = name.IndexOf('_');
        if (separator > 0 && name[..separator].Equals(category.Replace(" ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
            name = name[(separator + 1)..];
        return ProjectInputActions.FriendlyName(name);
    }
}
