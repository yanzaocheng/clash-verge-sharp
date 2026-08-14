using System.Collections.ObjectModel;
using System.Net.Http;
using ClashVerge.Core.Models;
using ClashVerge.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClashVerge.App.ViewModels;

/// <summary>
/// 自定义规则编辑。规则会插到订阅规则最前面，优先级最高。
/// </summary>
public sealed partial class CustomRulesViewModel(
    ConfigStore store,
    CoreManager core,
    ProfileManager profiles,
    MihomoApiClient api) : ObservableObject
{
    /// <summary>已保存的规则。</summary>
    public ObservableCollection<CustomRuleViewModel> Rules { get; } = [];

    /// <summary>规则类型下拉项。</summary>
    public ObservableCollection<RuleTypeOption> RuleTypeOptions { get; } =
        new(RuleTypes.All.Select(t => new RuleTypeOption(t, RuleTypes.Describe(t))));

    /// <summary>
    /// 可选的走向：内置目标 + 所有代理组 + 所有节点。
    /// 从内核实时拉取，用户才不用手打节点名（打错了规则会静默失效）。
    /// </summary>
    public ObservableCollection<string> TargetOptions { get; } = [];

    [ObservableProperty]
    private string _newType = RuleTypes.DomainSuffix;

    [ObservableProperty]
    private string _newValue = string.Empty;

    [ObservableProperty]
    private string _newTarget = string.Empty;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public void Reload()
    {
        var verge = store.LoadVerge();
        Rules.Clear();
        foreach (var rule in verge.CustomRules)
        {
            Rules.Add(new CustomRuleViewModel(rule, this));
        }

        UpdateStatus();
    }

    /// <summary>从内核拉取可选的目标。内核没起来时只给内置目标。</summary>
    [RelayCommand]
    public async Task RefreshTargetsAsync()
    {
        var selected = NewTarget;
        TargetOptions.Clear();

        foreach (var builtin in BuiltinTargets.All)
        {
            TargetOptions.Add(builtin);
        }

        try
        {
            var proxies = await api.GetProxiesAsync();

            // 代理组排在节点前面 —— 指向组比指向具体节点更耐用，
            // 节点名会随订阅更新变化，组名一般是稳定的。
            foreach (var group in proxies.Values
                         .Where(p => p.IsGroup && !p.Hidden)
                         .Select(p => p.Name)
                         .OrderBy(n => n, StringComparer.Ordinal))
            {
                TargetOptions.Add(group);
            }

            foreach (var node in proxies.Values
                         .Where(p => !p.IsGroup)
                         .Select(p => p.Name)
                         .Where(n => !BuiltinTargets.All.Contains(n, StringComparer.Ordinal))
                         .OrderBy(n => n, StringComparer.Ordinal))
            {
                TargetOptions.Add(node);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = "内核未运行，暂时只能选 DIRECT / REJECT";
        }

        // 刷新后尽量保留原来的选择。
        if (!string.IsNullOrEmpty(selected) && TargetOptions.Contains(selected))
        {
            NewTarget = selected;
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var rule = new CustomRule
        {
            Type = NewType,
            Value = NewValue.Trim(),
            Target = NewTarget,
            Enabled = true,
        };

        if (!rule.Validate(out var error))
        {
            Status = error;
            return;
        }

        var verge = store.LoadVerge();

        if (verge.CustomRules.Any(r =>
                r.Type == rule.Type &&
                string.Equals(r.Value, rule.Value, StringComparison.OrdinalIgnoreCase)))
        {
            Status = $"已存在针对 {rule.Value} 的同类规则";
            return;
        }

        verge.CustomRules.Add(rule);
        store.SaveVerge(verge);

        NewValue = string.Empty;
        Reload();
        await ApplyAsync();
        Status = $"已添加：{rule.Value} → {rule.Target}";
    }

    internal async Task DeleteAsync(CustomRuleViewModel item)
    {
        var verge = store.LoadVerge();
        verge.CustomRules.RemoveAll(r => r.Type == item.Type && r.Value == item.Value);
        store.SaveVerge(verge);

        Reload();
        await ApplyAsync();
        Status = $"已删除：{item.Value}";
    }

    internal async Task ToggleAsync(CustomRuleViewModel item)
    {
        var verge = store.LoadVerge();
        var rule = verge.CustomRules.FirstOrDefault(
            r => r.Type == item.Type && r.Value == item.Value);

        if (rule is null)
        {
            return;
        }

        rule.Enabled = item.Enabled;
        store.SaveVerge(verge);

        await ApplyAsync();
        UpdateStatus();
    }

    /// <summary>把规则变更下发给内核。规则改动只需热重载，不用重启进程。</summary>
    private async Task ApplyAsync()
    {
        IsBusy = true;
        try
        {
            await core.ReloadAsync(profiles.GetCurrentPath(), store.LoadVerge());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = $"应用失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void UpdateStatus()
    {
        var active = Rules.Count(r => r.Enabled);
        Status = Rules.Count == 0
            ? "还没有自定义规则。规则会优先于订阅自带的规则生效。"
            : $"{Rules.Count} 条规则，{active} 条启用中";
    }
}

/// <summary>规则类型下拉项，显示中文说明但存英文常量。</summary>
public sealed record RuleTypeOption(string Value, string Display);

/// <summary>列表里的一条规则。</summary>
public sealed partial class CustomRuleViewModel : ObservableObject
{
    private readonly CustomRulesViewModel _parent;

    public CustomRuleViewModel(CustomRule rule, CustomRulesViewModel parent)
    {
        _parent = parent;
        Type = rule.Type;
        Value = rule.Value;
        Target = rule.Target;
        _enabled = rule.Enabled;
    }

    public string Type { get; }
    public string Value { get; }
    public string Target { get; }

    public string TypeDisplay => RuleTypes.Describe(Type);

    [ObservableProperty]
    private bool _enabled;

    partial void OnEnabledChanged(bool value) => _ = _parent.ToggleAsync(this);

    [RelayCommand]
    private Task Delete() => _parent.DeleteAsync(this);
}
