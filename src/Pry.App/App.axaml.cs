using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.AspNetCore.Builder;
using Pry.Api;
using Pry.App.DesktopPet;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;

namespace Pry.App;

public sealed partial class App : Application
{
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayPetMenuItem;
    private NativeMenuItem? _trayUnlockPetItem;
    private IPryMainWindow? _mainWindow;
    private Services.ConversationSyncBus? _syncBus;
    private DesktopPetHostService? _desktopPetHost;
    private string? _dataDirectory;
    private PryBackendClient? _apiClient;
    private WebApplication? _backend;
    private HttpClient? _backendHttpClient;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Pry.App.Services.PryVisualTheme.Apply(new Pry.Core.Models.ThemePreferences());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnFrameworkInitializationCompleted();
            Dispatcher.UIThread.Post(() => _ = InitializeDesktopAsync(desktop));
            return;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeDesktopAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            // 配置根只建一次：发现用的数据目录与内嵌后端写的必须出自同一个 IConfiguration（F-1）。
            // 独立进程模式优先：本机已有别的 Pry 实例在跑后端时接上它，而不是再起一个宿主争同一份数据目录。
            // 发现只认那份目录里 runtime.json 的端口与令牌，界面层没有备用端口；文件缺席、进程已退出或连不上
            // 都回落到内嵌，那条路径由 Kestrel 自己选端口（:0）再读回来，用的还是这同一个 builder。
            var hostBuilder = BackendApplication.CreateHostBuilder();
            _dataDirectory = Pry.App.Services.BackendLocator.ResolveDataDirectory(hostBuilder);
            var discovered = await Pry.App.Services.BackendLocator.TryConnectAsync(hostBuilder);
            _backendHttpClient = discovered ?? await StartEmbeddedBackendAsync(hostBuilder);
            await CreateMainWindowAsync(desktop);
            CreateTrayIcon(desktop);
            _mainWindow!.HostWindow.Show();
        }
        catch (Exception ex)
        {
            await DisposeBackendAsync();
            ShowStartupFailure(desktop, ex);
        }
    }

    private async Task<HttpClient> StartEmbeddedBackendAsync(WebApplicationBuilder hostBuilder)
    {
        // 端口交给 Kestrel 自己选（:0）再读回来。先占一个空闲端口再让后端去绑会留一个窗口：
        // 别的进程可以在那个窗口里抢走同一个端口，于是发现文件写的是一个连不上的入口。
        hostBuilder.Configuration["Pry:Url"] = "http://127.0.0.1:0";
        _backend = await BackendApplication.BuildAsync(hostBuilder);
        await _backend.StartAsync();
        // 同进程内嵌时读同一个服务对象，不读 runtime.json：那份文件是给独立进程用的发现入口。
        return _backend.CreateBackendHttpClient();
    }

    private async Task CreateMainWindowAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var api = _apiClient = new PryBackendClient(_backendHttpClient ?? throw new InvalidOperationException("本地 API 客户端尚未建立。"));
        var preferences = await api.GetPreferencesAsync();
        _syncBus ??= new Services.ConversationSyncBus();
        if (_desktopPetHost is null)
        {
            var petsDir = string.IsNullOrWhiteSpace(_dataDirectory) ? null : Path.Combine(_dataDirectory, "desktop-pets");
            var registry = new DesktopPetRegistry(petsDir);
            _desktopPetHost = new DesktopPetHostService(api, _syncBus, registry);
            _desktopPetHost.OpenMainWindowRequested += () => _mainWindow?.ShowFromTray();
            _desktopPetHost.StateChanged += SyncDesktopPetIndicators;
        }
        var messenger = new PryMessengerWindow(api, _syncBus, _desktopPetHost.Registry);
        messenger.RestartRequested += () => RestartFrontendAsync(desktop);
        messenger.StorageRestartRequested += () => RestartWithBackendReloadAsync(desktop);
        messenger.DesktopPetPreferencesChanged += updated => _desktopPetHost?.ApplyPreferences(updated);
        messenger.ActiveConversationChanged += (roomId, character) => _syncBus.PublishActiveConversation(roomId, character);
        messenger.ToggleDesktopPetRequested += () => _ = _desktopPetHost?.ToggleEnabledAsync();
        messenger.EventStreamReArmed += () => _syncBus.PublishEventStreamReArmed();
        _mainWindow = messenger;
        desktop.MainWindow = _mainWindow.HostWindow;
        _desktopPetHost.ApplyPreferences(preferences.DesktopPet);
    }

    private void SyncDesktopPetIndicators()
    {
        var visible = _desktopPetHost?.IsVisible == true;
        if (_trayPetMenuItem is not null) _trayPetMenuItem.IsChecked = visible;
        if (_trayUnlockPetItem is not null) _trayUnlockPetItem.IsEnabled = _desktopPetHost?.IsClickThroughLocked == true;
        if (_mainWindow is PryMessengerWindow messenger) messenger.SetDesktopPetActiveIndicator(visible);
    }

    private void CloseDesktopPet()
    {
        _desktopPetHost?.Dispose();
        _desktopPetHost = null;
    }

    private async Task RestartFrontendAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_mainWindow is null) return;
        var previous = _mainWindow;
        await previous.PrepareForExitAsync(false);
        previous.HostWindow.Close();
        await CreateMainWindowAsync(desktop);
        _mainWindow!.HostWindow.Show();
        _mainWindow.HostWindow.Activate();
    }

    private async Task RestartWithBackendReloadAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_mainWindow is null) return;
        if (_backend is null)
        {
            await ShowInfoAsync("数据迁移完成", "用户数据已核对并迁移完毕。当前窗口连接的是外部独立后端，请手动重启后端与应用即可使用新数据目录。");
            return;
        }
        try
        {
            var previous = _mainWindow;
            CloseDesktopPet();
            await previous.PrepareForExitAsync(true);
            previous.HostWindow.Close();
            await DisposeBackendAsync();

            var hostBuilder = BackendApplication.CreateHostBuilder();
            _dataDirectory = Pry.App.Services.BackendLocator.ResolveDataDirectory(hostBuilder);
            _backendHttpClient = await StartEmbeddedBackendAsync(hostBuilder);
            await CreateMainWindowAsync(desktop);
            _mainWindow!.HostWindow.Show();
            _mainWindow.HostWindow.Activate();
        }
        catch (Exception ex)
        {
            await DisposeBackendAsync();
            ShowStartupFailure(desktop, ex);
        }
    }

    private void ShowStartupFailure(IClassicDesktopStyleApplicationLifetime desktop, Exception exception)
    {
        var exit = new Button { Content = "退出", HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = "Pry 启动失败",
            Icon = CreateApplicationIcon(),
            Width = 560,
            Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new Border
            {
                Padding = new Thickness(24),
                Child = new StackPanel
                {
                    Spacing = 16,
                    Children =
                    {
                        new TextBlock { Text = Services.NoticeContentFactory.StartupHeadline(PryErrorPresenter.Describe(exception)), FontSize = 18, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                        Services.NoticeContentFactory.Create(exception).Content,
                        exit
                    }
                }
            }
        };
        exit.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => desktop.Shutdown(1);
        desktop.MainWindow = dialog;
        dialog.Show();
    }

    private async Task DisposeBackendAsync()
    {
        if (_backend is not null)
        {
            try { await _backend.StopAsync(); }
            catch { }
            try { await _backend.DisposeAsync(); }
            catch { }
            _backend = null;
        }
        _backendHttpClient?.Dispose();
        _backendHttpClient = null;
    }

    private void CreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_mainWindow is null) return;
        var open = new NativeMenuItem("打开聊天窗口"); var model = new NativeMenuItem("查看模型链接信息");
        var topmost = new NativeMenuItem("聊天窗口始终置顶") { ToggleType = NativeMenuItemToggleType.CheckBox };
        var pet = _trayPetMenuItem = new NativeMenuItem("显示桌面桌宠") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = _desktopPetHost?.Preferences.Enabled == true };
        var unlockPet = _trayUnlockPetItem = new NativeMenuItem("解除桌宠穿透锁定") { IsEnabled = _desktopPetHost?.IsClickThroughLocked == true };
        var exit = new NativeMenuItem("退出…");
        open.Click += (_, _) => _mainWindow.ShowFromTray(); model.Click += async (_, _) => await ShowInfoAsync("模型链接信息", _mainWindow.ActiveModelLink);
        pet.Click += async (_, _) => { if (_desktopPetHost is not null) await _desktopPetHost.ToggleEnabledAsync(); };
        unlockPet.Click += (_, _) => _desktopPetHost?.SetClickThroughLocked(false);
        topmost.Click += (_, _) => { topmost.IsChecked = !topmost.IsChecked; _mainWindow.HostWindow.Topmost = topmost.IsChecked; }; exit.Click += async (_, _) => await AskExitAsync(desktop);
        var menu = new NativeMenu { Items = { open, model, new NativeMenuItemSeparator(), pet, unlockPet, topmost, new NativeMenuItemSeparator(), exit } };
        _trayIcon = new TrayIcon { ToolTipText = "Pry 本地陪伴助手", Menu = menu, Icon = CreateApplicationIcon(), IsVisible = true };
        if (_mainWindow is PryMessengerWindow messenger)
            messenger.UnreadChanged += count =>
            {
                if (_trayIcon is not null) _trayIcon.ToolTipText = count > 0 ? $"Pry · {count} 条未读消息" : "Pry 本地陪伴助手";
                open.Header = count > 0 ? $"打开聊天窗口（{count} 条未读）" : "打开聊天窗口";
            };
        _trayIcon.Clicked += (_, _) => _mainWindow.ShowFromTray(); TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
    }

    private static WindowIcon CreateApplicationIcon()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Pry.App/Assets/Pry.ico"));
        return new WindowIcon(stream);
    }

    /// <summary>接上别人的后端时，退出这一扇窗口不会关掉那个进程——提示必须说清事实，否则用户会以为模型服务已经停了。</summary>
    private string ExitNotice => _backend is not null
        ? "退出会同时关闭当前内嵌后端和本地模型服务。"
        : "本机另一个 Pry 实例正在运行后端；退出只会断开本窗口的连接，那个后端与它的模型服务会继续运行。";

    private async Task AskExitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_mainWindow is not PryMessengerWindow messenger) return;
        messenger.ShowFromTray();
        var result = await PryMessengerConfirmDialog.ShowAsync(messenger, "退出 Pry", "退出 Pry",
            ExitNotice,
            [
                new("cancel", "取消"),
                new("exit", "退出", Destructive: true)
            ], messenger.AccentColor);
        if (!Services.TrayExit.IsConfirmed(result)) return;
        await Services.TrayExit.RunAsync(
            async () => { CloseDesktopPet(); await _mainWindow!.PrepareForExitAsync(true); },
            DisposeBackendAsync,
            () => _trayIcon!.IsVisible = false,
            () => desktop.Shutdown());
    }

    private async Task ShowInfoAsync(string title, string message)
    {
        if (_mainWindow is null) return;
        _mainWindow.ShowFromTray();
        var dialog = new Window
        {
            Title = title, Width = 480, Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Services.PryVisualTheme.Get("Popup"),
            Icon = CreateApplicationIcon()
        };
        var close = new Button { Content = "关闭", Classes = { "primary" }, CornerRadius = new CornerRadius(15), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        dialog.Content = CreateDialogSurface(new StackPanel
        {
            Margin = new Thickness(24), Spacing = 18,
            Children = { new TextBlock { Text = message, FontSize = 14, LineHeight = 22, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, close }
        });
        await dialog.ShowDialog(_mainWindow.HostWindow);
    }

    private static Border CreateDialogCard(Control content) => new() { Background = Services.PryVisualTheme.Get("Card"), BorderBrush = Services.PryVisualTheme.Get("Border"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(18), Child = content };
    private static Control CreateDialogSurface(Control content) => new Grid { Background = Services.PryVisualTheme.Get("Popup"), Children = { content } };
}
