using System.Text;
using UnturnedAssistant.WinUI.Models;

namespace UnturnedAssistant.WinUI.Services;

public static class DatParser
{
    private static readonly string[] ChineseTranslationFiles =
    [
        "Chinese.dat",
        "Simplified_Chinese.dat",
        "SimplifiedChinese.dat",
        "Schinese.dat",
        "SChinese.dat",
        "Chinese_Simplified.dat",
    ];

    public static string? MapTypeToCategory(string itemType)
    {
        return itemType.ToLowerInvariant() switch
        {
            "gun" or "melee" or "throwable" or "charge" => "weapons",
            "magazine" or "sight" or "optics" or "optic" or "tactical" or "grip" or "barrel" => "ammo",
            "hat" or "mask" or "glasses" or "shirt" or "pants" or "vest" or "backpack" => "apparel",
            "vehicle" => "vehicles",
            "medical" or "food" or "water" => "medical",
            "structure" or "barricade" or "storage" or "sentry" or "generator" or "tank" or "trap" or "beacon" => "structures",
            "supply" or "tool" or "fuel" or "filter" or "key" or "box" or "map" or "compass"
                or "vehicle_repair_tool" or "arrest_end" or "arrest_start" or "cloud" or "detonator"
                or "farm" or "fisher" or "grower" or "library" or "oil_pump" or "refill" or "tire"
                or "vehicle_lockpick_tool" or "vehicle_paint_tool" => "resources",
            _ => null,
        };
    }

    public static Dictionary<string, string> ParseDatFile(string path)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return data;

        try
        {
            foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                var line = rawLine;
                var commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                if (commentIdx >= 0) line = line[..commentIdx];
                line = line.Trim().TrimStart('\uFEFF');
                if (string.IsNullOrEmpty(line)) continue;

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    data[parts[0]] = string.Join(' ', parts.Skip(1));
                }
            }
        }
        catch
        {
            // Ignore unreadable files
        }

        return data;
    }

    private static string NormalizeFilename(string name)
    {
        return name.ToLowerInvariant()
            .Replace(".dat", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal)
            .Trim();
    }

    private static string? FindTranslationFile(string dir, IEnumerable<string> filesToTry)
    {
        if (!Directory.Exists(dir)) return null;

        var available = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.dat"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(stem))
                {
                    available[NormalizeFilename(stem)] = file;
                }
            }
        }
        catch
        {
            return null;
        }

        foreach (var filename in filesToTry)
        {
            if (available.TryGetValue(NormalizeFilename(filename), out var found))
                return found;
        }

        return null;
    }

    public static (string Name, string Description) LoadSpecificTranslation(string dir, string lang)
    {
        IEnumerable<string> filesToTry = string.Equals(lang, "Chinese", StringComparison.OrdinalIgnoreCase)
            ? ChineseTranslationFiles.Append("English.dat")
            : ["English.dat"];

        var path = FindTranslationFile(dir, filesToTry);
        if (path is not null)
        {
            var translation = ParseDatFile(path);
            if (translation.TryGetValue("Name", out var name) && !string.IsNullOrWhiteSpace(name))
            {
                translation.TryGetValue("Description", out var desc);
                return (name, desc ?? string.Empty);
            }
        }

        return (string.Empty, string.Empty);
    }

    public static (string Name, string Description)? LoadItemNameAndDesc(
        string dir,
        string bundlesRoot,
        string preferredLang,
        string? modPath)
    {
        var (engName, engDesc) = LoadSpecificTranslation(dir, "English");

        var chiName = string.Empty;
        var chiDesc = string.Empty;

        if (string.Equals(preferredLang, "Chinese", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(modPath))
            {
                var baseParent = Path.GetDirectoryName(bundlesRoot) ?? bundlesRoot;
                try
                {
                    var relPath = Path.GetRelativePath(baseParent, dir);
                    if (!relPath.StartsWith("..", StringComparison.Ordinal))
                    {
                        var modDir = Path.Combine(modPath, relPath);
                        var modFile = FindTranslationFile(modDir, ChineseTranslationFiles);
                        if (modFile is not null)
                        {
                            var translation = ParseDatFile(modFile);
                            if (translation.TryGetValue("Name", out var n) && !string.IsNullOrWhiteSpace(n))
                            {
                                chiName = n;
                                chiDesc = translation.GetValueOrDefault("Description", string.Empty);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore path mismatch
                }
            }

            if (string.IsNullOrEmpty(chiName))
            {
                var localFile = FindTranslationFile(dir, ChineseTranslationFiles);
                if (localFile is not null)
                {
                    var translation = ParseDatFile(localFile);
                    var n = translation.GetValueOrDefault("Name", string.Empty);
                    if (!string.IsNullOrWhiteSpace(n))
                    {
                        chiName = n;
                        chiDesc = translation.GetValueOrDefault("Description", string.Empty);
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(engName) && string.IsNullOrEmpty(chiName))
        {
            var folderName = Path.GetFileName(dir);
            return (string.IsNullOrEmpty(folderName) ? "Unknown Item" : folderName, string.Empty);
        }

        if (!string.IsNullOrEmpty(chiName)
            && !string.IsNullOrEmpty(engName)
            && !string.Equals(chiName, engName, StringComparison.OrdinalIgnoreCase))
        {
            var combined = $"{engName} ({chiName})";
            var desc = !string.IsNullOrEmpty(chiDesc) ? chiDesc : engDesc;
            return (combined, desc);
        }

        if (!string.IsNullOrEmpty(chiName))
        {
            return (chiName, !string.IsNullOrEmpty(chiDesc) ? chiDesc : engDesc);
        }

        return (engName, engDesc);
    }

    // ── Blueprint Parsing ─────────────────────────────────────────────────────

    private static List<string> Tokenize(string input)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < input.Length)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '{' or '}' or '[' or ']')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < input.Length && input[i] != '"')
                {
                    sb.Append(input[i++]);
                }
                if (i < input.Length && input[i] == '"') i++;
                tokens.Add(sb.ToString());
            }
            else
            {
                var sb = new StringBuilder();
                while (i < input.Length)
                {
                    var nc = input[i];
                    if (char.IsWhiteSpace(nc) || nc is '{' or '}' or '[' or ']' or '"')
                        break;
                    sb.Append(nc);
                    i++;
                }
                tokens.Add(sb.ToString());
            }
        }
        return tokens;
    }

    private static BlueprintItem ParseItemQtyStr(string s)
    {
        s = s.Trim();
        var sepIdx = s.IndexOf(" x ", StringComparison.Ordinal);
        if (sepIdx >= 0)
        {
            var idOrGuid = s[..sepIdx].Trim();
            var amtStr = s[(sepIdx + 3)..].Trim();
            var amount = uint.TryParse(amtStr, out var parsed) ? parsed : 1u;
            return new BlueprintItem { IdOrGuid = idOrGuid, Amount = amount, IsTool = false };
        }
        return new BlueprintItem { IdOrGuid = s, Amount = 1, IsTool = false };
    }

    private static void ParseDirectListItemToken(string token, List<BlueprintItem> items)
    {
        token = token.Trim();
        if (string.IsNullOrEmpty(token) || token is "{" or "}" or "[" or "]") return;
        items.Add(ParseItemQtyStr(token));
    }

    private static Blueprint ParseSingleBlueprint(List<string> tokens)
    {
        var inputs = new List<BlueprintItem>();
        var outputs = new List<BlueprintItem>();
        var category = string.Empty;
        uint? skillLevel = null;
        string? skillName = null;

        var j = 0;
        while (j < tokens.Count)
        {
            var key = tokens[j];
            if (key is "CategoryTag" or "Type")
            {
                if (j + 1 < tokens.Count) { category = tokens[j + 1]; j += 2; } else j++;
            }
            else if (key is "Build" or "Skill_Level")
            {
                if (j + 1 < tokens.Count)
                {
                    if (uint.TryParse(tokens[j + 1], out var lvl)) skillLevel = lvl;
                    j += 2;
                }
                else j++;
            }
            else if (key == "Skill")
            {
                if (j + 1 < tokens.Count) { skillName = tokens[j + 1]; j += 2; } else j++;
            }
            else if (key is "InputItems" or "OutputItems")
            {
                var isInput = key == "InputItems";
                var targetList = isInput ? inputs : outputs;
                j++;
                if (j < tokens.Count)
                {
                    if (tokens[j] == "[")
                    {
                        j++;
                        while (j < tokens.Count && tokens[j] != "]")
                        {
                            if (tokens[j] == "{")
                            {
                                j++;
                                var itemId = string.Empty;
                                var amount = 1u;
                                var isTool = false;
                                while (j < tokens.Count && tokens[j] != "}")
                                {
                                    var subKey = tokens[j];
                                    if (subKey is "ID" or "Guid")
                                    {
                                        if (j + 1 < tokens.Count) { itemId = tokens[j + 1]; j += 2; } else j++;
                                    }
                                    else if (subKey == "Amount")
                                    {
                                        if (j + 1 < tokens.Count)
                                        {
                                            if (uint.TryParse(tokens[j + 1], out var amt)) amount = amt;
                                            j += 2;
                                        }
                                        else j++;
                                    }
                                    else if (isInput && subKey == "Delete")
                                    {
                                        if (j + 1 < tokens.Count)
                                        {
                                            if (string.Equals(tokens[j + 1], "false", StringComparison.OrdinalIgnoreCase))
                                                isTool = true;
                                            j += 2;
                                        }
                                        else j++;
                                    }
                                    else j++;
                                }

                                if (!string.IsNullOrEmpty(itemId))
                                {
                                    targetList.Add(new BlueprintItem
                                    {
                                        IdOrGuid = itemId,
                                        Amount = amount,
                                        IsTool = isTool,
                                    });
                                }
                                if (j < tokens.Count && tokens[j] == "}") j++;
                            }
                            else
                            {
                                ParseDirectListItemToken(tokens[j], targetList);
                                j++;
                            }
                        }
                        if (j < tokens.Count && tokens[j] == "]") j++;
                    }
                    else
                    {
                        targetList.Add(ParseItemQtyStr(tokens[j]));
                        j++;
                    }
                }
            }
            else
            {
                j++;
            }
        }

        string? skill;
        if (skillLevel is uint level)
        {
            var roman = level switch
            {
                1 => "Crafting I",
                2 => "Crafting II",
                3 => "Crafting III",
                _ => $"Crafting {level}",
            };

            if (skillName is not null)
            {
                var lower = skillName.ToLowerInvariant();
                skill = lower is "craft" or "crafting" ? roman : $"{skillName} {level}";
            }
            else
            {
                skill = roman;
            }
        }
        else
        {
            skill = skillName;
        }

        return new Blueprint
        {
            Inputs = inputs,
            Outputs = outputs,
            TypeOrCategory = category,
            Skill = skill,
            SkillLevel = skillLevel,
        };
    }

    private static List<Blueprint> ParseBlueprintsFromTokens(List<string> tokens)
    {
        var blueprints = new List<Blueprint>();
        var i = 0;
        while (i < tokens.Count)
        {
            if (tokens[i] == "{")
            {
                i++;
                var bpTokens = new List<string>();
                var braceCount = 1;
                while (i < tokens.Count)
                {
                    if (tokens[i] == "{") braceCount++;
                    else if (tokens[i] == "}")
                    {
                        braceCount--;
                        if (braceCount == 0)
                        {
                            i++;
                            break;
                        }
                    }
                    bpTokens.Add(tokens[i]);
                    i++;
                }
                blueprints.Add(ParseSingleBlueprint(bpTokens));
            }
            else
            {
                i++;
            }
        }
        return blueprints;
    }

    private static List<Blueprint> ParseOldBlueprints(Dictionary<string, string> properties)
    {
        var blueprints = new List<Blueprint>();
        uint bpIdx = 0;

        while (properties.ContainsKey($"Blueprint_{bpIdx}_Type"))
        {
            var prefix = $"Blueprint_{bpIdx}_";
            var bpType = properties.GetValueOrDefault($"{prefix}Type", string.Empty);

            var inputs = new List<BlueprintItem>();
            var outputs = new List<BlueprintItem>();

            uint suppliesCount = 0;
            if (properties.TryGetValue($"{prefix}Supplies", out var scStr))
                uint.TryParse(scStr, out suppliesCount);

            for (uint sIdx = 0; sIdx < suppliesCount; sIdx++)
            {
                var supplyPrefix = $"{prefix}Supply_{sIdx}_";
                if (properties.TryGetValue($"{supplyPrefix}ID", out var sId))
                {
                    var amount = properties.TryGetValue($"{supplyPrefix}Amount", out var aStr) && uint.TryParse(aStr, out var a) ? a : 1u;
                    inputs.Add(new BlueprintItem { IdOrGuid = sId, Amount = amount, IsTool = false });
                }
            }

            if (suppliesCount == 0)
            {
                var supplyPrefix = $"{prefix}Supply_0_";
                if (properties.TryGetValue($"{supplyPrefix}ID", out var sId))
                {
                    var amount = properties.TryGetValue($"{supplyPrefix}Amount", out var aStr) && uint.TryParse(aStr, out var a) ? a : 1u;
                    inputs.Add(new BlueprintItem { IdOrGuid = sId, Amount = amount, IsTool = false });
                }
            }

            if (properties.TryGetValue($"{prefix}Tool", out var toolId))
            {
                inputs.Add(new BlueprintItem { IdOrGuid = toolId, Amount = 1, IsTool = true });
            }

            var productId = properties.GetValueOrDefault($"{prefix}Product", "this");
            uint outAmount = 1;
            if (properties.TryGetValue($"{prefix}Amount", out var amtStr) && uint.TryParse(amtStr, out var parsedAmt))
                outAmount = parsedAmt;
            else if (properties.TryGetValue($"{prefix}Products", out var prodStr) && uint.TryParse(prodStr, out var parsedProd))
                outAmount = parsedProd;

            outputs.Add(new BlueprintItem { IdOrGuid = productId, Amount = outAmount, IsTool = false });

            uint? skillLevel = properties.TryGetValue($"{prefix}Build", out var buildStr) && uint.TryParse(buildStr, out var lvl)
                ? lvl
                : null;

            string? skill = skillLevel switch
            {
                1 => "Crafting I",
                2 => "Crafting II",
                3 => "Crafting III",
                _ => null,
            };

            blueprints.Add(new Blueprint
            {
                Inputs = inputs,
                Outputs = outputs,
                TypeOrCategory = bpType,
                Skill = skill,
                SkillLevel = skillLevel,
                MapIndex = bpIdx,
            });

            bpIdx++;
        }

        return blueprints;
    }

    public static (string? Guid, List<Blueprint> Blueprints, Dictionary<string, string> Properties)
        ParseDatFileWithBlueprints(string path)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        string? guid = null;
        var blueprints = new List<Blueprint>();
        var scopeDepth = 0;

        if (!File.Exists(path))
            return (guid, blueprints, properties);

        try
        {
            var insideBlueprintsBlock = false;
            var bpText = new StringBuilder();
            var bracketCount = 0;

            foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                var line = rawLine;
                var commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                if (commentIdx >= 0) line = line[..commentIdx];
                line = line.Trim().TrimStart('\uFEFF');
                if (string.IsNullOrEmpty(line)) continue;

                if (insideBlueprintsBlock)
                {
                    bpText.Append(line).Append(' ');
                    foreach (var c in line)
                    {
                        if (c == '[') bracketCount++;
                        else if (c == ']') bracketCount--;
                    }
                    if (bracketCount <= 0)
                    {
                        insideBlueprintsBlock = false;
                        blueprints.AddRange(ParseBlueprintsFromTokens(Tokenize(bpText.ToString())));
                    }
                    continue;
                }

                if (line == "Blueprints")
                {
                    insideBlueprintsBlock = true;
                    bracketCount = 0;
                    bpText.Clear();
                    continue;
                }

                if (line.StartsWith("Blueprints", StringComparison.Ordinal) && line.Contains('['))
                {
                    insideBlueprintsBlock = true;
                    bracketCount = 0;
                    bpText.Clear();
                    var bpPart = line["Blueprints".Length..];
                    bpText.Append(bpPart).Append(' ');
                    foreach (var c in bpPart)
                    {
                        if (c == '[') bracketCount++;
                        else if (c == ']') bracketCount--;
                    }
                    if (bracketCount <= 0)
                    {
                        insideBlueprintsBlock = false;
                        blueprints.AddRange(ParseBlueprintsFromTokens(Tokenize(bpText.ToString())));
                    }
                    continue;
                }

                if (scopeDepth > 0)
                {
                    foreach (var c in line)
                    {
                        if (c is '{' or '[') scopeDepth++;
                        else if (c is '}' or ']') scopeDepth = Math.Max(0, scopeDepth - 1);
                    }
                    continue;
                }

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var key = parts[0];
                    var val = string.Join(' ', parts.Skip(1));
                    if (key == "GUID") guid = val;
                    properties[key] = val;
                }

                foreach (var c in line)
                {
                    if (c is '{' or '[') scopeDepth++;
                    else if (c is '}' or ']') scopeDepth = Math.Max(0, scopeDepth - 1);
                }
            }

            blueprints.AddRange(ParseOldBlueprints(properties));
        }
        catch
        {
            // Ignore unreadable files
        }

        return (guid, blueprints, properties);
    }
}
