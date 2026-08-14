using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using ClashVerge.Core.Models;
using ClashVerge.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace ClashVerge.App.ViewModels;

/// <summary>订阅页：导入、切换、更新、删除。</summary>
public sealed partial class ProfilePageViewModel(
    ProfileManager profiles,
    CoreManager core,
    ConfigStore store,
    CustomRulesViewModel customRules) : ObservableObject
{
    public ObservableCollection<ProfileItemViewModel> Items { get; } = [];

    /// <summary>自定义规则子面板，展示在订阅列表下方。</summary>
    public CustomRulesViewModel CustomRules { get; } = customRules;

    /// <summary>导入框里的订阅链接。</summary>
    [ObservableProperty]
    private string _importUrl = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = string.Empty;

    /// <summary>订阅切换后触发，让主窗口重载内核并刷新代理页。</summary>
    public event Func<Task>? ProfileActivated;

    public void Reload()
    {
        var config = profiles.Load();
        Items.Clear();
        foreach (var item in config.Items)
        {
            Items.Add(new ProfileItemViewModel(item, item.Uid == config.Current, this));
        }

        Status = Items.Count == 0 ? "还没有订阅，先导入一个" : $"{Items.Count} 个订阅";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var url = ImportUrl.Trim();
        if (string.IsNullOrEmpty(url))
        {
            Status = "请输入订阅链接";
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            Status = "链接格式不正确，需要 http:// 或 https:// 开头";
            return;
        }

        IsBusy = true;
        Status = "正在下载订阅…";
        try
        {
            var item = await profiles.ImportFromUrlAsync(url);
            ImportUrl = string.Empty;
            Reload();
            Status = $"已导入「{item.Name}」";
            await ActivateAsync(item.Uid);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            Status = $"导入失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Clash 配置文件",
            Filter = "YAML 配置|*.yaml;*.yml|所有文件|*.*",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var item = await profiles.ImportFromFileAsync(dialog.FileName);
            Reload();
            Status = $"已导入「{item.Name}」";
            await ActivateAsync(item.Uid);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Status = $"导入失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>启用某个订阅：写入索引后让内核热重载。</summary>
    internal async Task ActivateAsync(string uid)
    {
        IsBusy = true;
        try
        {
            profiles.SetCurrent(uid);
            Reload();

            await core.ReloadAsync(profiles.GetCurrentPath(), store.LoadVerge());
            if (ProfileActivated is not null)
            {
                await ProfileActivated.Invoke();
            }

            Status = "已切换订阅";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            Status = $"切换失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal async Task UpdateAsync(ProfileItemViewModel item)
    {
        item.IsUpdating = true;
        Status = $"正在更新「{item.Name}」…";
        try
        {
            await profiles.UpdateAsync(item.Uid);
            Reload();

            // 更新的是当前启用项时，要让内核重新加载才生效。
            if (item.IsCurrent)
            {
                await core.ReloadAsync(profiles.GetCurrentPath(), store.LoadVerge());
                if (ProfileActivated is not null)
                {
                    await ProfileActivated.Invoke();
                }
            }

            Status = "更新完成";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            Status = $"更新失败: {ex.Message}";
        }
        finally
        {
            item.IsUpdating = false;
        }
    }

    internal void Delete(ProfileItemViewModel item)
    {
        profiles.Delete(item.Uid);
        Reload();
        Status = $"已删除「{item.Name}」";
    }
}

/// <summary>订阅列表中的一项。</summary>
public sealed partial class ProfileItemViewModel : ObservableObject
{
    private readonly ProfilePageViewModel _parent;

    public ProfileItemViewModel(ProfileItem item, bool isCurrent, ProfilePageViewModel parent)
    {
        _parent = parent;
        Uid = item.Uid;
        Name = string.IsNullOrWhiteSpace(item.Name) ? "(未命名)" : item.Name;
        Url = item.Url ?? string.Empty;
        IsRemote = item.Type == ProfileType.Remote;
        IsCurrent = isCurrent;
        UpdatedText = item.Updated == 0
            ? "从未更新"
            : $"更新于 {item.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";

        if (item.Extra is { Total: > 0 } extra)
        {
            TrafficText = $"{FormatBytes(extra.Used)} / {FormatBytes(extra.Total)}";
            UsagePercent = Math.Min(100, extra.Used * 100.0 / extra.Total);
            ExpireText = extra.Expire > 0
                ? $"到期 {DateTimeOffset.FromUnixTimeSeconds(extra.Expire).ToLocalTime():yyyy-MM-dd}"
                : string.Empty;
        }
    }

    public string Uid { get; }
    public string Name { get; }
    public string Url { get; }
    public bool IsRemote { get; }
    public string UpdatedText { get; }
    public string TrafficText { get; } = string.Empty;
    public string ExpireText { get; } = string.Empty;
    public double UsagePercent { get; }
    public bool HasTraffic => !string.IsNullOrEmpty(TrafficText);

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _isUpdating;

    [RelayCommand]
    private Task Activate() => IsCurrent ? Task.CompletedTask : _parent.ActivateAsync(Uid);

    [RelayCommand]
    private Task Update() => _parent.UpdateAsync(this);

    [RelayCommand]
    private void Delete() => _parent.Delete(this);

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
