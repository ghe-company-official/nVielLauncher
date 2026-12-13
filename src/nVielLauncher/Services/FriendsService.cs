using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace nVielLauncher.Services;

/// <summary>Разобранный код-приглашение NVI1-… из клиентского мода.</summary>
public sealed record FriendInvite(string Address, int Port, string FriendCode, string Nickname);

/// <summary>Результат действия со списком друзей или группой.</summary>
public sealed record FriendsActionResult(bool Ok, string Message);

/// <summary>Строка списка друзей для экрана лаунчера.</summary>
public sealed class FriendEntry
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string Note { get; init; } = "";

    public string ShortCode => FriendsService.ShortCode(Code);

    public string Initials => ShortCode.Length >= 2 ? ShortCode[..2] : ShortCode;

    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (string.IsNullOrWhiteSpace(Note) ? "Друг " + ShortCode : Note)
        : Name;

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Note) && !string.Equals(Note, DisplayName, StringComparison.Ordinal))
                parts.Add(Note);
            parts.Add("Код " + ShortCode);
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Reads and updates the Friends data of the nViel client mod without starting Minecraft.
/// Everything lives in &lt;gameDir&gt;/nviel: friends/friends.json, friends/identity.json and
/// the active config (configs/*.nvl) that decides whether the Friends module starts.
/// </summary>
public sealed class FriendsService
{
    public const int DefaultPort = 25255;
    public const string FriendCodePrefix = "NV1-";
    public const string InviteCodePrefix = "NVI1-";
    public const string FirewallRuleName = "nViel Friends";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly SettingsService _settings;

    public FriendsService(SettingsService settings)
    {
        _settings = settings;
    }

    public string GameNvielDirectory =>
        Path.Combine(_settings.Current.EffectiveGameDirectory, "nviel");

    public string FriendsDirectory => Path.Combine(GameNvielDirectory, "friends");

    public string FriendsFile => Path.Combine(FriendsDirectory, "friends.json");

    public string IdentityFile => Path.Combine(FriendsDirectory, "identity.json");

    private string GlobalsFile => Path.Combine(GameNvielDirectory, "globals.nvl");

    // ------------------------------------------------------------------ profile

    /// <summary>Public friend code stored by the mod: NV1- + base64 public key.</summary>
    public string? FriendCode
    {
        get
        {
            try
            {
                if (!File.Exists(IdentityFile)) return null;
                var root = JsonNode.Parse(File.ReadAllText(IdentityFile, Encoding.UTF8)) as JsonObject;
                var value = root?["public"]?.GetValue<string>();
                return string.IsNullOrWhiteSpace(value) ? null : FriendCodePrefix + value;
            }
            catch (Exception ex)
            {
                Log.Write("FRIENDS: не удалось прочитать identity.json: " + ex.Message);
                return null;
            }
        }
    }

    public bool HasIdentity => !string.IsNullOrWhiteSpace(FriendCode);

    public string Nickname
    {
        get
        {
            var stored = ReadFriendsRoot()["nickname"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(stored)) return stored.Trim();
            return string.IsNullOrWhiteSpace(_settings.Current.Nickname)
                ? "nViel"
                : _settings.Current.Nickname.Trim();
        }
    }

    public string Mode => ReadFriendsRoot()["mode"]?.GetValue<string>() ?? "";

    public int HostPort
    {
        get
        {
            try
            {
                return ReadFriendsRoot()["hostPort"]?.GetValue<int>() ?? DefaultPort;
            }
            catch
            {
                return DefaultPort;
            }
        }
    }

    public string LastJoin => ReadFriendsRoot()["lastJoin"]?.GetValue<string>() ?? "";

    public IReadOnlyList<FriendEntry> Friends()
    {
        var list = new List<FriendEntry>();
        try
        {
            var root = ReadFriendsRoot();
            if (root["friends"] is not JsonArray array) return list;

            foreach (var node in array)
            {
                if (node is not JsonObject item) continue;
                var code = item["code"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(code)) continue;

                list.Add(new FriendEntry
                {
                    Code = code.Trim(),
                    Name = item["name"]?.GetValue<string>() ?? "",
                    Note = item["note"]?.GetValue<string>() ?? ""
                });
            }
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось прочитать список друзей: " + ex.Message);
        }

        return list;
    }

    public void SaveNickname(string nickname)
    {
        var clean = (nickname ?? "").Trim();
        if (clean.Length > 32) clean = clean[..32];

        var root = ReadFriendsRoot();
        root["nickname"] = clean;
        WriteFriendsRoot(root);

        // Keep the module setting in sync, otherwise the mod overwrites the nickname with
        // the Minecraft session name on the next start.
        EnsureModEnabled(clean, null);
    }

    // ------------------------------------------------------------------ invites

    /// <summary>Builds the same NVI1- invite string the mod uses, or null without an identity.</summary>
    public string? BuildInvite(string address, int port)
    {
        var code = FriendCode;
        if (string.IsNullOrWhiteSpace(code)) return null;

        var host = string.IsNullOrWhiteSpace(address) ? LocalAddresses().FirstOrDefault() ?? "127.0.0.1" : address.Trim();
        var payload = new JsonObject
        {
            ["a"] = host,
            ["p"] = Math.Clamp(port <= 0 ? DefaultPort : port, 1024, 65535),
            ["c"] = code,
            ["n"] = Nickname
        };

        return InviteCodePrefix + Base64UrlEncode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
    }

    public bool TryParseInvite(string raw, out FriendInvite invite, out string error)
    {
        invite = new FriendInvite("", DefaultPort, "", "");
        error = "";
        var value = (raw ?? "").Trim();

        if (value.Length == 0)
        {
            error = "Вставь код-приглашение, который прислал друг.";
            return false;
        }

        if (!value.StartsWith(InviteCodePrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "Код должен начинаться с NVI1-";
            return false;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Base64UrlDecode(value[InviteCodePrefix.Length..]));
            var root = JsonNode.Parse(json) as JsonObject;
            var address = root?["a"]?.GetValue<string>() ?? "";
            var code = root?["c"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(code))
            {
                error = "В коде нет адреса или кода друга.";
                return false;
            }

            var port = root?["p"]?.GetValue<int>() ?? DefaultPort;
            if (port is < 1024 or > 65535)
            {
                error = "В коде указан некорректный порт.";
                return false;
            }

            invite = new FriendInvite(
                address.Trim(),
                port,
                code.Trim(),
                root?["n"]?.GetValue<string>()?.Trim() ?? "");
            return true;
        }
        catch
        {
            error = "Код-приглашение повреждён — попроси друга скопировать его заново.";
            return false;
        }
    }

    /// <summary>Creates a hosted group: saves host mode and enables Friends before launch.</summary>
    public string CreateHost(int port, string? nickname, string? address)
    {
        port = Math.Clamp(port <= 0 ? DefaultPort : port, 1024, 65535);
        var clean = (nickname ?? "").Trim();
        if (clean.Length > 32) clean = clean[..32];

        var root = ReadFriendsRoot();
        if (clean.Length > 0) root["nickname"] = clean;
        root["mode"] = "host";
        root["hostPort"] = port;
        WriteFriendsRoot(root);

        EnsureModEnabled(clean.Length > 0 ? clean : null, port);
        Log.Write($"FRIENDS: создана группа на порту {port}.");

        return BuildInvite(address ?? "", port) ?? "";
    }

    /// <summary>Saves join mode with the invite code and enables Friends before launch.</summary>
    public FriendsActionResult Join(string raw)
    {
        if (!TryParseInvite(raw, out var invite, out var error))
            return new FriendsActionResult(false, error);

        var root = ReadFriendsRoot();
        root["mode"] = "join";
        root["lastJoin"] = raw.Trim();

        // Add the host immediately so the friends list is correct before the game starts.
        AddFriendToRoot(root, invite.FriendCode, invite.Nickname);
        WriteFriendsRoot(root);

        EnsureModEnabled(null, null);
        Log.Write($"FRIENDS: вход в группу {invite.Nickname} ({invite.Address}:{invite.Port}).");
        return new FriendsActionResult(true,
            "Подключаемся к " + (string.IsNullOrWhiteSpace(invite.Nickname) ? "другу" : invite.Nickname));
    }

    public void ClearMode()
    {
        var root = ReadFriendsRoot();
        root["mode"] = "";
        root["hostPort"] = 0;
        WriteFriendsRoot(root);
        Log.Write("FRIENDS: режим группы сброшен.");
    }

    public FriendsActionResult AddFriend(string rawCode, string name)
    {
        var code = (rawCode ?? "").Trim();
        if (code.Length == 0) return new FriendsActionResult(false, "Вставь код друга (NV1-…)");
        if (!code.StartsWith(FriendCodePrefix, StringComparison.OrdinalIgnoreCase))
            return new FriendsActionResult(false, "Код друга должен начинаться с NV1-");
        if (string.Equals(code, FriendCode, StringComparison.OrdinalIgnoreCase))
            return new FriendsActionResult(false, "Это твой собственный код.");

        var root = ReadFriendsRoot();
        var message = AddFriendToRoot(root, code, (name ?? "").Trim());
        WriteFriendsRoot(root);
        return new FriendsActionResult(true, message);
    }

    public bool RemoveFriend(string code)
    {
        var root = ReadFriendsRoot();
        if (root["friends"] is not JsonArray array) return false;

        var removed = false;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is not JsonObject item) continue;
            var itemCode = item["code"]?.GetValue<string>();
            if (!string.Equals(itemCode, code, StringComparison.OrdinalIgnoreCase)) continue;
            array.RemoveAt(i);
            removed = true;
        }

        if (removed) WriteFriendsRoot(root);
        return removed;
    }

    // ------------------------------------------------------------------ module config

    /// <summary>
    /// Turns the Friends module on in the active instance config and restores the session
    /// automatically, so launching the game really opens the saved group.
    /// </summary>
    public bool EnsureModEnabled(string? nickname, int? port)
    {
        try
        {
            var configName = "default";
            if (File.Exists(GlobalsFile))
            {
                var globals = JsonNode.Parse(File.ReadAllText(GlobalsFile, Encoding.UTF8)) as JsonObject;
                var stored = globals?["config"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(stored)) configName = stored.Trim();
            }

            var configPath = Path.Combine(GameNvielDirectory, "configs", configName + ".nvl");
            if (!File.Exists(configPath))
            {
                configName = "default";
                configPath = Path.Combine(GameNvielDirectory, "configs", configName + ".nvl");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

            var root = File.Exists(configPath)
                ? JsonNode.Parse(File.ReadAllText(configPath, Encoding.UTF8)) as JsonObject
                : new JsonObject { ["config"] = configName };
            root ??= new JsonObject { ["config"] = configName };
            if (root["modules"] is not JsonObject modules)
            {
                modules = new JsonObject();
                root["modules"] = modules;
            }

            if (modules["Friends"] is not JsonObject friends)
            {
                friends = new JsonObject
                {
                    ["toggled"] = true,
                    ["bind"] = -1,
                    ["settings"] = new JsonObject()
                };
                modules["Friends"] = friends;
            }

            friends["toggled"] = true;
            friends["bind"] ??= -1;

            if (friends["settings"] is not JsonObject settings)
            {
                settings = new JsonObject();
                friends["settings"] = settings;
            }

            settings["Восстанавливать сессию"] = true;
            if (!string.IsNullOrWhiteSpace(nickname)) settings["Ник"] = nickname.Trim();
            if (port is > 0) settings["Порт группы"] = (double)port.Value;

            var temp = configPath + ".nviel-tmp";
            File.WriteAllText(temp, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(temp, configPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось включить модуль Friends: " + ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------ network helpers

    public static string ShortCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "--------";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim()));
        return Convert.ToHexString(hash, 0, 4);
    }

    /// <summary>IPv4 addresses of this PC, private LAN ranges first.</summary>
    public static IReadOnlyList<string> LocalAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up) continue;
                if (network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var unicast in network.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var text = unicast.Address.ToString();
                    if (text.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    if (!result.Contains(text)) result.Add(text);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось получить локальные адреса: " + ex.Message);
        }

        return result
            .OrderByDescending(IsPrivate)
            .ThenBy(address => address, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsPrivate(string address)
    {
        if (address.StartsWith("10.", StringComparison.Ordinal) ||
            address.StartsWith("192.168.", StringComparison.Ordinal))
            return true;

        var parts = address.Split('.');
        return parts.Length == 4 &&
               parts[0] == "172" &&
               int.TryParse(parts[1], out var second) &&
               second is >= 16 and <= 31;
    }

    public static bool IsPortFree(int port)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when the inbound rule for the group port already exists.</summary>
    public static bool IsFirewallRulePresent()
    {
        try
        {
            var start = new ProcessStartInfo("netsh",
                $"advfirewall firewall show rule name=\"{FirewallRuleName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(4000);
            return process.HasExited && process.ExitCode == 0 &&
                   output.Contains(FirewallRuleName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Starts an elevated netsh command; Windows shows the UAC prompt.</summary>
    public static bool AddFirewallRule(int port)
    {
        try
        {
            var start = new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow " +
                $"protocol=TCP localport={Math.Clamp(port, 1, 65535)} profile=private,domain")
            {
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true
            };
            Process.Start(start);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось добавить правило брандмауэра: " + ex.Message);
            return false;
        }
    }

    public void OpenFolder()
    {
        Directory.CreateDirectory(FriendsDirectory);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", FriendsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось открыть папку друзей: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ json helpers

    private JsonObject ReadFriendsRoot()
    {
        try
        {
            if (!File.Exists(FriendsFile)) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(FriendsFile, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex)
        {
            Log.Write("FRIENDS: не удалось прочитать friends.json: " + ex.Message);
            return new JsonObject();
        }
    }

    private void WriteFriendsRoot(JsonObject root)
    {
        Directory.CreateDirectory(FriendsDirectory);
        var temp = FriendsFile + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(temp, FriendsFile, overwrite: true);
    }

    private static string AddFriendToRoot(JsonObject root, string code, string name)
    {
        if (root["friends"] is not JsonArray array)
        {
            array = new JsonArray();
            root["friends"] = array;
        }

        foreach (var node in array)
        {
            if (node is not JsonObject existing) continue;
            if (!string.Equals(existing["code"]?.GetValue<string>(), code, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(name))
            {
                existing["name"] = name;
                existing["note"] ??= "";
            }
            return "Этот друг уже добавлен";
        }

        array.Add(new JsonObject
        {
            ["code"] = code,
            ["name"] = name,
            ["note"] = ""
        });

        if (root["known"] is not JsonObject known)
        {
            known = new JsonObject();
            root["known"] = known;
        }
        known[code] = name;

        return "Друг добавлен";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        switch (text.Length % 4)
        {
            case 2: text += "=="; break;
            case 3: text += "="; break;
        }
        return Convert.FromBase64String(text);
    }
}
