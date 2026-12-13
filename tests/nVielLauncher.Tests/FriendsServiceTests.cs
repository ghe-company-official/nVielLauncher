using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using nVielLauncher.Services;
using Xunit;

namespace nVielLauncher.Tests;

public sealed class FriendsServiceTests : IDisposable
{
    private readonly string _root;

    public FriendsServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nviel-friends-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private FriendsService CreateService(string? publicKey = "AAAA")
    {
        var settings = new SettingsService(new LauncherSettings { GameDirectory = _root });
        var service = new FriendsService(settings);
        var friendsRoot = Path.Combine(_root, "nviel", "friends");
        Directory.CreateDirectory(friendsRoot);

        if (publicKey is not null)
        {
            File.WriteAllText(Path.Combine(friendsRoot, "identity.json"),
                "{\"private\":\"x\",\"public\":\"" + publicKey + "\"}", new UTF8Encoding(false));
        }

        Directory.CreateDirectory(Path.Combine(_root, "nviel", "configs"));
        File.WriteAllText(Path.Combine(_root, "nviel", "globals.nvl"),
            "{\"config\":\"best\"}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "nviel", "configs", "best.nvl"),
            "{\"config\":\"best\",\"modules\":{}}", new UTF8Encoding(false));
        return service;
    }

    [Fact]
    public void ReadsFriendCodeFromIdentity()
    {
        var service = CreateService("PUBKEY");

        Assert.True(service.HasIdentity);
        Assert.Equal("NV1-PUBKEY", service.FriendCode);
        Assert.Equal(FriendsService.ShortCode("NV1-PUBKEY"), FriendsService.ShortCode(service.FriendCode));
    }

    [Fact]
    public void InviteRoundTripsAddressPortCodeAndName()
    {
        var service = CreateService("PUBKEY");
        service.SaveNickname("ghe");

        var invite = service.BuildInvite("192.168.1.7", 25255);
        Assert.NotNull(invite);
        Assert.StartsWith(FriendsService.InviteCodePrefix, invite);

        Assert.True(service.TryParseInvite(invite!, out var parsed, out var error));
        Assert.Equal("", error);
        Assert.Equal("192.168.1.7", parsed.Address);
        Assert.Equal(25255, parsed.Port);
        Assert.Equal("NV1-PUBKEY", parsed.FriendCode);
        Assert.Equal("ghe", parsed.Nickname);
    }

    [Fact]
    public void BrokenInviteIsReported()
    {
        var service = CreateService();

        Assert.False(service.TryParseInvite("NVI1-not-base64", out _, out var error));
        Assert.NotEqual("", error);
        Assert.False(service.TryParseInvite("192.168.1.7:25255", out _, out error));
    }

    [Fact]
    public void CreateHostSavesModeAndEnablesModule()
    {
        var service = CreateService("PUBKEY");

        var invite = service.CreateHost(26000, "Nick", "10.0.0.5");
        Assert.StartsWith(FriendsService.InviteCodePrefix, invite);
        Assert.Equal("host", service.Mode);
        Assert.Equal(26000, service.HostPort);

        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "nviel", "configs", "best.nvl")))!;
        var friends = config["modules"]!["Friends"]!;
        Assert.True(friends["toggled"]!.GetValue<bool>());
        Assert.True(friends["settings"]!["Восстанавливать сессию"]!.GetValue<bool>());
        Assert.Equal("Nick", friends["settings"]!["Ник"]!.GetValue<string>());
        Assert.Equal(26000, friends["settings"]!["Порт группы"]!.GetValue<double>());
    }

    [Fact]
    public void JoinSavesModeAndAddsHostFriend()
    {
        var host = CreateService("HOSTKEY");
        host.SaveNickname("Host");
        var invite = host.BuildInvite("192.168.0.2", 25255)!;

        var guestRoot = Path.Combine(Path.GetTempPath(), "nviel-friends-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(guestRoot);
        var guest = new FriendsService(new SettingsService(new LauncherSettings { GameDirectory = guestRoot }));

        var result = guest.Join(invite);
        Assert.True(result.Ok);
        Assert.StartsWith("Подключаемся", result.Message);
        Assert.Equal("join", guest.Mode);
        Assert.Equal(invite, guest.LastJoin);

        var friend = Assert.Single(guest.Friends());
        Assert.Equal("NV1-HOSTKEY", friend.Code);
        Assert.Equal("Host", friend.Name);

        try { Directory.Delete(guestRoot, recursive: true); } catch { }
    }

    [Fact]
    public void AddFriendRejectsOwnAndForeignCodes()
    {
        var service = CreateService("PUBKEY");

        Assert.Contains("собственный", service.AddFriend("NV1-PUBKEY", "").Message);
        Assert.Contains("NV1-", service.AddFriend("XYZ", "").Message);

        var added = service.AddFriend("NV1-OTHER", "Other");
        Assert.True(added.Ok);
        Assert.Equal("Друг добавлен", added.Message);
        Assert.Single(service.Friends());

        var duplicate = service.AddFriend("NV1-OTHER", "");
        Assert.True(duplicate.Ok);
        Assert.Equal("Этот друг уже добавлен", duplicate.Message);
        Assert.Single(service.Friends());

        Assert.True(service.RemoveFriend("NV1-OTHER"));
        Assert.Empty(service.Friends());
    }

    [Fact]
    public void ClearingModeLeavesFriendsListIntact()
    {
        var service = CreateService("PUBKEY");
        service.CreateHost(25255, null, null);
        service.AddFriend("NV1-OTHER", "Other");

        service.ClearMode();

        Assert.Equal("", service.Mode);
        Assert.Single(service.Friends());
    }
}
