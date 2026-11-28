using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Utils;
using static TagsApi.Tags;
using System.Text.Json.Serialization;

namespace Tags;

public class Config : BasePluginConfig
{
    public Settings Settings { get; set; } = new();
    public Commands Commands { get; set; } = new();
    public Tag Default { get; set; } = new() { ScoreTag = string.Empty, ChatTag = "{Grey}[Player]", ChatColor = "{White}", NameColor = "{TeamColor}" };
    public List<Tag> Tags { get; set; } = [];

    // Compiled index, rebuilt only when the config changes (load + reload)
    // Avoids re-scanning the full Tags list on every player join
    [JsonIgnore]
    public Dictionary<string, Tag> SteamIdTags { get; private set; } = [];
    [JsonIgnore]
    public List<Tag> GroupTags { get; private set; } = [];
    [JsonIgnore]
    public List<Tag> PermissionTags { get; private set; } = [];

    // Cleans the command lists and checks color tokens, returns one warning per problem
    public List<string> Validate()
    {
        List<string> warnings = [];

        Commands.TagsReload = CleanCommands(Commands.TagsReload, nameof(Commands.TagsReload), "no reload command is registered, css_admins_reload still reloads the config", warnings);
        Commands.Visibility = CleanCommands(Commands.Visibility, nameof(Commands.Visibility), "players cannot hide their tags", warnings);

        CheckColors("[Settings] Tag", Settings.Tag, false, warnings);
        CheckColors("[Settings] DeadName", Settings.DeadName, true, warnings);
        CheckColors("[Settings] NoneName", Settings.NoneName, true, warnings);
        CheckColors("[Settings] SpecName", Settings.SpecName, true, warnings);
        CheckColors("[Settings] TName", Settings.TName, true, warnings);
        CheckColors("[Settings] CTName", Settings.CTName, true, warnings);
        CheckTagColors("[Default]", Default, warnings);

        for (int i = 0; i < Tags.Count; i++)
            CheckTagColors(EntryName(i, Tags[i]), Tags[i], warnings);

        return warnings;
    }

    // Trims and checks every Role, skipped entries add a warning
    public void BuildIndex(List<string> warnings)
    {
        SteamIdTags = new Dictionary<string, Tag>(StringComparer.Ordinal);
        GroupTags = [];
        PermissionTags = [];
        Dictionary<string, int> firstEntry = new(StringComparer.Ordinal);

        for (int i = 0; i < Tags.Count; i++)
        {
            Tag tag = Tags[i];
            string entry = EntryName(i, tag);
            string role = tag.Role?.Trim() ?? string.Empty;

            if (role.Length == 0)
            {
                warnings.Add($"{entry} has no Role, it is skipped");
                continue;
            }

            if (role[0] is '#' or '@')
            {
                if (role.Length == 1)
                {
                    warnings.Add($"{entry} has no group or permission name after {role}, it is skipped");
                    continue;
                }
            }
            else if (!IsSteamId64(role))
            {
                warnings.Add($"{entry} is not a SteamID64, #group or @permission, it is skipped");
                continue;
            }

            if (!firstEntry.TryAdd(role, i + 1))
            {
                warnings.Add($"{entry} repeats the Role of entry {firstEntry[role]}, the first entry is used and this one is skipped");
                continue;
            }

            tag.Role = role;
            switch (role[0])
            {
                case '#':
                    GroupTags.Add(tag);
                    break;
                case '@':
                    PermissionTags.Add(tag);
                    break;
                default:
                    SteamIdTags[role] = tag;
                    break;
            }
        }

        if (SteamIdTags.Count == 0 && GroupTags.Count == 0 && PermissionTags.Count == 0)
            warnings.Add("no usable [[Tags]] entries, every player gets the [Default] tag");
    }

    private static string EntryName(int index, Tag tag)
    {
        return string.IsNullOrEmpty(tag.Role) ? $"[[Tags]] entry {index + 1}" : $"[[Tags]] entry {index + 1} (Role \"{tag.Role}\")";
    }

    // SteamID64 is 17 digits
    private static bool IsSteamId64(string role)
    {
        return role.Length == 17 && role[0] != '0' && role.All(char.IsAsciiDigit);
    }

    private static string[] CleanCommands(string[] names, string key, string emptyResult, List<string> warnings)
    {
        List<string> cleaned = [];
        foreach (string raw in names)
        {
            string name = raw.Trim();
            if (name.Length == 0)
                warnings.Add($"[Commands] {key} has an empty command name, it is skipped");
            else if (cleaned.Contains(name, StringComparer.OrdinalIgnoreCase))
                warnings.Add($"[Commands] {key} lists {name} twice, the second one is skipped");
            else
                cleaned.Add(name);
        }

        if (cleaned.Count == 0)
            warnings.Add($"[Commands] {key} is empty, {emptyResult}");

        return [.. cleaned];
    }

    private static void CheckTagColors(string entry, Tag tag, List<string> warnings)
    {
        CheckColors(entry + " ChatTag", tag.ChatTag, true, warnings);
        CheckColors(entry + " NameColor", tag.NameColor, true, warnings);
        CheckColors(entry + " ChatColor", tag.ChatColor, true, warnings);
    }

    private static void CheckColors(string field, string? value, bool allowTeamColor, List<string> warnings)
    {
        foreach (string token in TagExtensions.UnknownColorTokens(value, allowTeamColor))
            warnings.Add($"{field} has the unknown color token {token}, it is shown as typed");
    }
}

public class Settings
{
    public string Tag { get; set; } = "{Red}[CSS] ";
    public string DeadName { get; set; } = "☠";
    public string NoneName { get; set; } = "{White}(NONE)";
    public string SpecName { get; set; } = "{Purple}(SPEC)";
    public string TName { get; set; } = "{Yellow}(T)";
    public string CTName { get; set; } = "{Blue}(CT)";
    public List<string> VisibilityPermissions { get; set; } = ["@css/admin", "@css/root"];
    public Dictionary<CsTeam, string> TeamNames = [];

    public void Init()
    {
        Tag = Tag.ReplaceColorTags();

        TeamNames = new Dictionary<CsTeam, string>
        {
            [CsTeam.None] = NoneName,
            [CsTeam.Spectator] = SpecName,
            [CsTeam.Terrorist] = TName,
            [CsTeam.CounterTerrorist] = CTName,
        };
    }
}

public class Commands
{
    public string[] TagsReload { get; set; } = ["css_tags_reload"];
    public string[] Visibility { get; set; } = ["css_toggletags", "css_visibility"];
}