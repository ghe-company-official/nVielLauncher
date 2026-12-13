using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using nVielLauncher.Services;

namespace nVielLauncher.Views;

public partial class FriendsView : UserControl, IRefreshable
{
    private readonly ObservableCollection<FriendEntry> _friends = new();
    private Storyboard? _ambient;
    private bool _ambientStarted;
    private string _invite = "";

    public FriendsView()
    {
        InitializeComponent();
        FriendsList.ItemsSource = _friends;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Refresh();
        SyncAmbient();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _ambient?.Stop(this);
        _ambient = null;
        _ambientStarted = false;
    }

    private void SyncAmbient()
    {
        if (!AppServices.Settings.Current.AnimationsEnabled)
        {
            _ambient?.Stop(this);
            _ambient = null;
            _ambientStarted = false;
            return;
        }

        if (_ambientStarted) return;
        _ambientStarted = true;
        if (Resources["FriendsAmbient"] is Storyboard storyboard)
        {
            _ambient = storyboard;
            storyboard.Begin(this, true);
        }
    }

    public void Refresh()
    {
        var friends = AppServices.Friends;

        var nickname = friends.Nickname;
        if (string.IsNullOrWhiteSpace(NickBox.Text) || !NickBox.IsKeyboardFocused)
            NickBox.Text = nickname;
        AvatarText.Text = Initials(nickname);

        var code = friends.FriendCode;
        FriendCodeText.Text = string.IsNullOrWhiteSpace(code)
            ? "появится после первого запуска игры"
            : code;
        ShortCodeText.Text = string.IsNullOrWhiteSpace(code)
            ? "identity.json создаст мод"
            : "short " + FriendsService.ShortCode(code);

        if (string.IsNullOrWhiteSpace(AddressBox.Text))
            AddressBox.Text = FriendsService.LocalAddresses().FirstOrDefault() ?? "127.0.0.1";

        var port = friends.HostPort;
        if (string.IsNullOrWhiteSpace(PortBox.Text) || !PortBox.IsKeyboardFocused)
            PortBox.Text = (port > 0 ? port : FriendsService.DefaultPort).ToString();

        var mode = friends.Mode;
        ModeBadge.Text = mode switch
        {
            "host" => "хост · порт " + port,
            "join" => "вход по коду",
            _ => "не в группе"
        };
        ClearModeButton.Visibility = mode.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        if (mode == "host")
        {
            _invite = friends.BuildInvite(AddressBox.Text.Trim(), port) ?? "";
            InvitePanel.Visibility = Visibility.Visible;
            InviteText.Text = string.IsNullOrWhiteSpace(_invite)
                ? "Код-приглашение появится после первого запуска игры (нужна личность Friends)."
                : _invite;
        }
        else
        {
            _invite = "";
            InvitePanel.Visibility = Visibility.Collapsed;
        }

        LaunchGroupButton.IsEnabled = mode.Length > 0;

        _friends.Clear();
        foreach (var friend in friends.Friends()) _friends.Add(friend);

        CountBadge.Text = _friends.Count + " " + Plural(_friends.Count, "друг", "друга", "друзей");
        EmptyState.Visibility = _friends.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SubHeader.Text = mode switch
        {
            "host" => "Группа сохранена — игра поднимет её при следующем запуске",
            "join" => "Вход сохранён — игра подключится к другу при следующем запуске",
            _ => "Группа nViel без серверов: создай её до запуска игры"
        };

        SyncNetwork(port);

        JoinStatus.Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush");
        if (mode == "join" && !string.IsNullOrWhiteSpace(friends.LastJoin))
            JoinStatus.Text = "Сохранён вход в группу. Можно запускать игру.";
    }

    private void SyncNetwork(int port)
    {
        var address = FriendsService.LocalAddresses().FirstOrDefault() ?? "127.0.0.1";
        var free = FriendsService.IsPortFree(port);
        NetworkText.Text = "LAN " + address + " · порт " + port + (free ? " свободен" : " занят (возможно, группа уже запущена)");
        FirewallButton.Content = FriendsService.IsFirewallRulePresent()
            ? "Брандмауэр: разрешён"
            : "Брандмауэр";
    }

    private static string Initials(string nickname)
    {
        var text = (nickname ?? "").Trim();
        return text.Length == 0 ? "N" : text[..1].ToUpperInvariant();
    }

    private static string Plural(int count, string one, string few, string many)
    {
        var mod100 = Math.Abs(count) % 100;
        var mod10 = mod100 % 10;
        if (mod100 is >= 11 and <= 14) return many;
        return mod10 switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many
        };
    }

    private void SaveNick_Click(object sender, RoutedEventArgs e)
    {
        var nickname = (NickBox.Text ?? "").Trim();
        if (nickname.Length == 0)
        {
            Notify.Show("Ник не сохранён", "Введи ник в группе.", "error");
            return;
        }

        AppServices.Friends.SaveNickname(nickname);
        Refresh();
        Notify.Show("Ник сохранён", nickname, "success");
    }

    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        var code = AppServices.Friends.FriendCode;
        if (string.IsNullOrWhiteSpace(code))
        {
            Notify.Show("Кода пока нет", "Запусти игру один раз — мод создаст личность и код NV1-…", "error");
            return;
        }

        Copy(code, "Код друга скопирован");
    }

    private void RefreshAddress_Click(object sender, RoutedEventArgs e)
    {
        AddressBox.Text = FriendsService.LocalAddresses().FirstOrDefault() ?? "127.0.0.1";
        Refresh();
    }

    private void CreateGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse((PortBox.Text ?? "").Trim(), out var port) || port is < 1024 or > 65535)
        {
            Notify.Show("Порт не подходит", "Выбери порт от 1024 до 65535.", "error");
            return;
        }

        var address = (AddressBox.Text ?? "").Trim();
        if (address.Length == 0)
        {
            Notify.Show("Нет адреса", "Оставь локальный IP или укажи адрес, который видят друзья.", "error");
            return;
        }

        if (!FriendsService.IsPortFree(port))
        {
            Notify.Show("Порт занят", "Порт " + port + " уже используется. Выбери другой или закрой игру.", "error");
            return;
        }

        _invite = AppServices.Friends.CreateHost(port, NickBox.Text, address);
        Refresh();

        if (string.IsNullOrWhiteSpace(_invite))
        {
            Notify.Show("Группа создана", "Код-приглашение появится после первого запуска игры.", "success");
        }
        else
        {
            Copy(_invite, "Группа создана, приглашение скопировано");
        }
    }

    private void CopyInvite_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_invite))
        {
            Notify.Show("Приглашения пока нет", "Создай группу и запусти игру один раз.", "error");
            return;
        }

        Copy(_invite, "Приглашение скопировано");
    }

    private void LaunchGroup_Click(object sender, RoutedEventArgs e)
    {
        var mode = AppServices.Friends.Mode;
        if (mode.Length == 0)
        {
            Notify.Show("Группа не выбрана", "Создай группу или войди по коду.", "error");
            return;
        }

        // Re-apply before launch: the config may have been rewritten by the game since.
        AppServices.Friends.EnsureModEnabled(
            mode == "host" ? (NickBox.Text ?? "").Trim() : null,
            mode == "host" ? AppServices.Friends.HostPort : null);

        Launch();
    }

    private void Join_Click(object sender, RoutedEventArgs e)
    {
        var raw = (InviteBox.Text ?? "").Trim();
        var result = AppServices.Friends.Join(raw);

        if (result.StartsWith("Подключаемся", StringComparison.Ordinal))
        {
            JoinStatus.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
            JoinStatus.Text = result;
            InviteBox.Text = "";
            Refresh();
            Notify.Show("Вход сохранён", result, "success");
            Launch();
            return;
        }

        JoinStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        JoinStatus.Text = result;
    }

    private void AddFriend_Click(object sender, RoutedEventArgs e)
    {
        var result = AppServices.Friends.AddFriend(FriendCodeBox.Text ?? "", FriendNameBox.Text ?? "");
        var added = result is "Друг добавлен";
        Notify.Show(added ? "Друг добавлен" : "Не получилось", result, added ? "success" : "error");
        if (!added) return;

        FriendCodeBox.Text = "";
        FriendNameBox.Text = "";
        Refresh();
    }

    private void CopyFriend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FriendEntry friend }) return;
        Copy(friend.Code, "Код друга скопирован");
    }

    private void RemoveFriend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FriendEntry friend }) return;
        if (!AppServices.Friends.RemoveFriend(friend.Code)) return;
        Refresh();
        Notify.Show("Друг убран", friend.DisplayName);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void ClearMode_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Friends.ClearMode();
        Refresh();
        Notify.Show("Режим сброшен", "Игра запустится без группы.");
    }

    private void Firewall_Click(object sender, RoutedEventArgs e)
    {
        if (FriendsService.IsFirewallRulePresent())
        {
            Notify.Show("Брандмауэр", "Правило для nViel Friends уже существует.", "success");
            return;
        }

        int.TryParse((PortBox.Text ?? "").Trim(), out var port);
        if (FriendsService.AddFirewallRule(port is > 0 ? port : FriendsService.DefaultPort))
        {
            Notify.Show("Подтверди в Windows", "Разреши netsh изменить правила брандмауэра, затем нажми «Обновить».");
        }
    }

    private void Folder_Click(object sender, RoutedEventArgs e) => AppServices.Friends.OpenFolder();

    private void Launch() => (Window.GetWindow(this) as MainWindow)?.StartLaunch();

    private static void Copy(string text, string title)
    {
        try
        {
            Clipboard.SetText(text);
            Notify.Show(title, text.Length > 60 ? text[..57] + "…" : text, "success");
        }
        catch
        {
            Notify.Show("Не удалось скопировать", "Буфер обмена занят другим приложением.", "error");
        }
    }
}
