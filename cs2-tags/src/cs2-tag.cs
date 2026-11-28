using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Config;
using CounterStrikeSharp.API.Modules.Entities;
using CounterStrikeSharp.API.Modules.Utils;
using TagsApi;
using static Tags.TagExtensions;
using static TagsApi.Tags;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Tags;

// 369 = .NET10
[MinimumApiVersion(369)]
public class Tags : BasePlugin
{
    public override string ModuleName => "Tags";
    public override string ModuleVersion => "1.2.0";
    public override string ModuleAuthor => "schwarper, Marchand";

    internal static readonly ConcurrentDictionary<ulong, Tag> PlayerTagsList = new();
    // Attribute types set through ITagApi, kept across tag refreshes until ResetAttribute or disconnect
    internal static readonly ConcurrentDictionary<ulong, TagType> PlayerTagOverrides = new();
    internal static readonly TagsAPI Api = new();
    private static Tags? _instance;
    internal static Tags Instance
    {
        get => _instance ?? throw new InvalidOperationException("Tags.Instance accessed before Load() completed.");
        private set => _instance = value;
    }
    public Config Config { get; private set; } = new();

    private readonly List<string> _tagsReloadCommands = [];
    private readonly List<string> _visibilityCommands = [];

    // Minimum interval between command-triggered reloads. Each reload is a synchronous
    // config file read plus O(players) admin lookups, clan-tag writes and client events.
    private const long ReloadCooldownMs = 2000;
    private long _lastReloadTick = -ReloadCooldownMs;
    private long _lastGroupsReloadTick = -ReloadCooldownMs;

    public override void Load(bool hotReload)
    {
        // Config first so a bad file fails Load & disposes the attribute event handlers
        ApplyConfig(ReadConfig());

        Instance = this;
        TagsApiHost.Attach(Api);

        foreach (string command in Config.Commands.TagsReload)
        {
            AddCommand(command, "Tags Reload", Command_Tags_Reload);
            _tagsReloadCommands.Add(command);
        }

        foreach (string command in Config.Commands.Visibility)
        {
            AddCommand(command, "Visibility", Command_Visibility);
            _visibilityCommands.Add(command);
        }
        
        AddCommandListener("say", OnSayCommand, HookMode.Pre);
        AddCommandListener("say_team", OnSayTeamCommand, HookMode.Pre);
        AddCommandListener("css_admins_reload", Command_Admins_Reloads, HookMode.Pre);
        AddCommandListener("css_groups_reload", Command_Groups_Reload, HookMode.Pre);

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnClientAuthorized>(OnClientAuthorized);

        // Server.MapName is null before the first map, when GetPlayers() would throw
        if (!string.IsNullOrEmpty(Server.MapName))
            ReloadTags();
    }

    public override void Unload(bool hotReload)
    {
        foreach (string command in _tagsReloadCommands)
            RemoveCommand(command, Command_Tags_Reload);
        _tagsReloadCommands.Clear();

        foreach (string command in _visibilityCommands)
            RemoveCommand(command, Command_Visibility);
        _visibilityCommands.Clear();

        RemoveCommandListener("css_admins_reload", Command_Admins_Reloads, HookMode.Pre);
        RemoveCommandListener("css_groups_reload", Command_Groups_Reload, HookMode.Pre);
        RemoveCommandListener("say", OnSayCommand, HookMode.Pre);
        RemoveCommandListener("say_team", OnSayTeamCommand, HookMode.Pre);

        RemoveListener<Listeners.OnMapStart>(OnMapStart);
        RemoveListener<Listeners.OnClientAuthorized>(OnClientAuthorized);

        TagsApiHost.Detach(Api);
        Api.ClearSubscribers();

        // Clear only clan tags this plugin wrote, a player's own Steam clan tag stays
        try
        {
            if (!string.IsNullOrEmpty(Server.MapName))
            {
                foreach (CCSPlayerController player in Utilities.GetPlayers())
                {
                    if (player.HasTagIdentity() && PlayerTagsList.TryGetValue(player.SteamID, out Tag? tag) && tag.Visibility && player.Clan == tag.ScoreTag)
                        player.SetScoreTag(string.Empty);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Clearing clan tags on unload failed");
        }

        PlayerTagsList.Clear();
        PlayerTagOverrides.Clear();
        _instance = null;
    }

    // Returns the number of config warnings, each one is logged
    private int ApplyConfig(Config config)
    {
        List<string> warnings = config.Validate();
        config.Settings.Init();
        config.BuildIndex(warnings);
        Config = config;

        foreach (string warning in warnings)
            Logger.LogWarning("cs2-tags.toml: {Warning}", warning);

        return warnings.Count;
    }

    private Config ReadConfig()
    {
        string name = Path.GetFileName(ModuleDirectory);
        string configDir = Path.Combine(new FileInfo(typeof(ConfigManager).Assembly.Location).Directory!.Parent!.FullName, "configs", "plugins", name);
        string tomlPath = Path.Combine(configDir, name + ".toml");

        if (!File.Exists(tomlPath))
        {
            string examplePath = Path.Combine(ModuleDirectory, "cs2-tags.example.toml");
            if (!File.Exists(examplePath))
                throw new FileNotFoundException($"Neither {tomlPath} nor the shipped example {examplePath} exists", tomlPath);

            Directory.CreateDirectory(configDir);
            File.Copy(examplePath, tomlPath);
            Logger.LogInformation("Created {TomlPath} from {ExamplePath}", tomlPath, examplePath);
        }

        string jsonPath = Path.Combine(configDir, name + ".json");
        if (File.Exists(jsonPath))
            Logger.LogWarning("{JsonPath} is ignored, cs2-tags reads {TomlPath}. The json file can be deleted.", jsonPath, tomlPath);

        return ConfigManager.Load<Config>(name);
    }

    private bool TryReloadConfig(out string error, out int warnings)
    {
        Config old = Config;

        try
        {
            warnings = ApplyConfig(ReadConfig());
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Reloading cs2-tags.toml failed, the previous config is kept");

            string message = ex.Message;
            int newline = message.IndexOf('\n');
            string firstLine = (newline >= 0 ? message[..newline] : message).TrimEnd();
            error = firstLine.Length > 0 ? firstLine : ex.GetType().Name;
            warnings = 0;
            return false;
        }

        if (!old.Commands.TagsReload.SequenceEqual(Config.Commands.TagsReload) || !old.Commands.Visibility.SequenceEqual(Config.Commands.Visibility))
            Logger.LogInformation("[Commands] changes take effect after css_plugins reload cs2-tags");

        error = string.Empty;
        return true;
    }

    private void ReloadConfigAndReply(CCSPlayerController? player, CommandInfo info)
    {
        if (!TryReloadConfig(out string error, out int warnings))
        {
            info.ReplyToCommand(Config.Settings.Tag + Localizer.ForPlayer(player, "cs2-tags.toml reload failed, the previous config is kept") + ": " + error);
            return;
        }

        ReloadTags();

        string reply = warnings == 0
            ? Localizer.ForPlayer(player, "cs2-tags.toml reloaded, tags refreshed.")
            : Localizer.ForPlayer(player, "cs2-tags.toml reloaded with {0} warnings, see the server log. Tags refreshed.", warnings);
        info.ReplyToCommand(Config.Settings.Tag + reply);
    }

    private void OnMapStart(string mapName)
    {
        ReloadTags();
    }

    private void OnClientAuthorized(int playerSlot, SteamID steamId)
    {
        // No-op while the slot has no fully connected controller, player_connect_full resolves the tag then
        CCSPlayerController? player = Utilities.GetPlayerFromSlot(playerSlot);
        if (player != null)
            ReloadTags(player);
    }

    public HookResult Command_Admins_Reloads(CCSPlayerController? player, CommandInfo info)
    {
        if (player != null && !AdminManager.PlayerHasPermissions(player, "@css/generic"))
            return HookResult.Continue;

        if (TryBeginReload(ref _lastReloadTick))
            ReloadConfigAndReply(player, info);

        return HookResult.Continue;
    }

    public HookResult Command_Groups_Reload(CCSPlayerController? player, CommandInfo info)
    {
        if (player != null && !AdminManager.PlayerHasPermissions(player, "@css/generic"))
            return HookResult.Continue;

        // Tags only, a groups reload does not change the tags config
        if (TryBeginReload(ref _lastGroupsReloadTick))
            ReloadTags();

        return HookResult.Continue;
    }

    [RequiresPermissions("@css/root")]
    public void Command_Tags_Reload(CCSPlayerController? player, CommandInfo info)
    {
        if (!TryBeginReload(ref _lastReloadTick))
        {
            info.ReplyToCommand(Config.Settings.Tag + Localizer.ForPlayer(player, "Tags were reloaded a moment ago, try again shortly."));
            return;
        }

        ReloadConfigAndReply(player, info);
    }

    private static bool TryBeginReload(ref long lastTick)
    {
        long now = Environment.TickCount64;
        if (now - lastTick < ReloadCooldownMs)
            return false;

        lastTick = now;
        return true;
    }

    [CommandHelper(whoCanExecute: CommandUsage.CLIENT_ONLY)]
    public void Command_Visibility(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.HasTagIdentity())
        {
            return;
        }

        if (!player.HasVisibilityPermission())
        {
            info.ReplyToCommand(Config.Settings.Tag + Localizer.ForPlayer(player, "Missing required permission to use this command."));
            return;
        }

        if (player.GetVisibility())
        {
            player.SetVisibility(false);
            info.ReplyToCommand(Config.Settings.Tag + Localizer.ForPlayer(player, "Tags are now hidden"));
        }
        else
        {
            player.SetVisibility(true);
            info.ReplyToCommand(Config.Settings.Tag + Localizer.ForPlayer(player, "Tags are now visible"));
        }
    }

    [GameEventHandler]
    public HookResult OnPlayerConnect(EventPlayerConnectFull @event, GameEventInfo info)
    {
        if (@event.Userid is not CCSPlayerController player || !player.HasTagIdentity())
            return HookResult.Continue;

        // Fires again after a map change, RefreshPlayerTag keeps state of players who stayed connected
        RefreshPlayerTag(player);
        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Pre)]
    public HookResult OnPlayerDisconnect(EventPlayerDisconnect @event, GameEventInfo info)
    {
        if (@event.Userid is not CCSPlayerController player || !player.IsValid || player.IsBot || player.SteamID == 0)
            return HookResult.Continue;

        PlayerTagsList.TryRemove(player.SteamID, out _);
        PlayerTagOverrides.TryRemove(player.SteamID, out _);
        return HookResult.Continue;
    }

    [GameEventHandler(HookMode.Pre)]
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        if (@event.Userid is not CCSPlayerController player || !player.HasTagIdentity())
            return HookResult.Continue;

        var tag = GetOrCreatePlayerTag(player, false);
        player.SetScoreTag(player.GetVisibility() ? tag.ScoreTag : string.Empty, force: true);
        return HookResult.Continue;
    }

    public HookResult OnSayCommand(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.HasTagIdentity())
            return HookResult.Continue;

        string firstArg = info.GetArg(1);
        if (string.IsNullOrEmpty(firstArg))
            return HookResult.Continue;

        return ProcessChatCommand(player, firstArg, GetSayText(info), false);
    }
    
    public HookResult OnSayTeamCommand(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.HasTagIdentity())
            return HookResult.Continue;

        string firstArg = info.GetArg(1);
        if (string.IsNullOrEmpty(firstArg))
            return HookResult.Continue;

        return ProcessChatCommand(player, firstArg, GetSayText(info), true);
    }

    private static bool IsCssChatCommand(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        return StartsWithAny(text, CoreConfig.PublicChatTrigger) || StartsWithAny(text, CoreConfig.SilentChatTrigger);
    }

    // Chat box text is as one quoted argument, and console or bind text unquoted, so read all of ArgString
    private static string GetSayText(CommandInfo info)
    {
        string text = info.ArgString;
        return text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;
    }

    private static bool StartsWithAny(string text, IEnumerable<string> prefixes)
    {
        foreach (string prefix in prefixes)
        {
            if (prefix.Length > 0 && text.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private HookResult ProcessChatCommand(CCSPlayerController player, string firstArg, string message, bool teamMessage)
    {
        if (!player.IsValid)
            return HookResult.Continue;

        if (IsCssChatCommand(firstArg))
            return HookResult.Continue;

        var tag = GetOrCreatePlayerTag(player, false);

        MessageProcess messageProcess = new()
        {
            Player = player,
            Tag = !player.GetVisibility() ? Config.Default.Clone() : tag.Clone(),
            Message = message.RemoveCurlyBraceContent(),
            PlayerName = player.PlayerName.SanitizeName(),
            ChatSound = tag.ChatSound,
            TeamMessage = teamMessage
        };

        HookResult hookResult = Api.MessageProcessPre(messageProcess);

        if (hookResult >= HookResult.Handled)
            return hookResult;

        string deadname = player.PawnIsAlive || player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist) ? string.Empty : Config.Settings.DeadName;
        string teamname = messageProcess.TeamMessage ? player.Team.Name() : string.Empty;

        Tag playerData = messageProcess.Tag;

        CsTeam team = player.Team;
        messageProcess.PlayerName = FormatMessage(team, deadname, teamname, playerData.ChatTag ?? string.Empty, playerData.NameColor ?? string.Empty, messageProcess.PlayerName);
        messageProcess.Message = FormatMessage(team, playerData.ChatColor ?? string.Empty, messageProcess.Message);

        hookResult = Api.MessageProcess(messageProcess);

        if (hookResult >= HookResult.Handled)
            return hookResult;

        // Send the formatted message
        string formattedMessage = $"{messageProcess.PlayerName}{ChatColors.White}{(messageProcess.Message?.StartsWith(' ') == true ? ":" : ": ")}{messageProcess.Message}";

        if (messageProcess.TeamMessage)
        {
            // Send to team only
            foreach (var p in Utilities.GetPlayers())
            {
                if (p.IsValid && p.Team == player.Team)
                    p.PrintToChat(formattedMessage);
            }
        }
        else
        {
            // Send to all players
            Server.PrintToChatAll(formattedMessage);
        }

        Api.MessageProcessPost(messageProcess);

        return HookResult.Handled; // Block the original message
    }
}