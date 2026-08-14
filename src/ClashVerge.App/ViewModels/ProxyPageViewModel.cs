using System.Collections.ObjectModel;
using System.Net.Http;
using ClashVerge.Core.Models;
using ClashVerge.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClashVerge.App.ViewModels;

/// <summary>代理页：展示代理组、切换节点、测延迟。</summary>
public sealed partial class ProxyPageViewModel(
    MihomoApiClient api,
    ConfigStore store,
    ConfigGenerator generator) : ObservableObject
{
    /// <summary>代理组列表。仅包含可展示的组，隐藏组会被过滤掉。</summary>
    public ObservableCollection<ProxyGroupViewModel> Groups { get; } = [];

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = string.Empty;

    /// <summary>从内核重新拉取代理组。内核未就绪时静默返回。</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var proxies = await api.GetProxiesAsync();
            if (proxies.Count == 0)
            {
                Status = "内核未运行或无代理数据";
                Groups.Clear();
                return;
            }

            // 不同模式下起作用的组不一样，展示也要跟着变：
            //   rule   —— 按规则分流，各业务组都有效，但 GLOBAL 用不上
            //   global —— 全部流量走 GLOBAL，其余组一概不生效
            //   direct —— 全部直连，没有任何组参与
            // 对应上游 proxy_view.rs 把 GLOBAL 单独存放、不混进 groups 列表的做法。
            var mode = store.LoadVerge().Mode;

            if (mode == ClashMode.Direct)
            {
                Groups.Clear();
                Status = "直连模式：所有流量不走代理，代理组不生效";
                return;
            }

            // 按配置文件里的书写顺序排列。接口是按字母序返回的，会把「主代理」
            // 这类中文名的核心组甩到最底下，用户翻不到。
            var order = generator.GetGroupOrder();
            var rank = order
                .Select((name, index) => (name, index))
                .ToDictionary(x => x.name, x => x.index, StringComparer.Ordinal);

            var isGlobal = mode == ClashMode.Global;

            var groups = proxies.Values
                .Where(p => p.IsGroup && !p.Hidden)
                // 全局模式只留 GLOBAL，其余模式反过来把 GLOBAL 排除掉。
                .Where(p => p.Name.Equals("GLOBAL", StringComparison.Ordinal) == isGlobal)
                .OrderBy(p => rank.TryGetValue(p.Name, out var i) ? i : int.MaxValue)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToList();

            // 增量更新而不是清空重建，避免刷新时 UI 闪烁、滚动位置丢失。
            // 返回值是本次新建的组 —— 只有它们才允许被自动展开。
            var created = SyncGroups(groups, proxies);

            Status = isGlobal
                ? "全局模式：所有流量走 GLOBAL 组"
                : $"{Groups.Count} 个代理组";

            // 全局模式下只有一个组，新建时直接展开省一次点击。
            // 限定「新建」很关键：否则每次定时刷新都会把用户手动收起的组重新撑开。
            if (isGlobal && created.Count == 1)
            {
                created[0].IsExpanded = true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = "无法连接内核";
            Groups.Clear();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 把最新的组列表同步进 <see cref="Groups"/>，返回本次新建的组。
    /// 用增量更新而不是清空重建，刷新时才不会闪烁、丢失展开状态和滚动位置。
    /// </summary>
    private List<ProxyGroupViewModel> SyncGroups(
        List<ProxyNode> groups, Dictionary<string, ProxyNode> allProxies)
    {
        var wanted = groups.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);

        for (var i = Groups.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Groups[i].Name))
            {
                Groups.RemoveAt(i);
            }
        }

        var created = new List<ProxyGroupViewModel>();

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var existing = Groups.FirstOrDefault(g => g.Name == group.Name);
            if (existing is null)
            {
                var vm = new ProxyGroupViewModel(group, allProxies, this);
                Groups.Insert(Math.Min(i, Groups.Count), vm);
                created.Add(vm);
            }
            else
            {
                existing.Update(group, allProxies);

                // 组顺序可能因为换订阅而变化，把已存在的项挪到正确位置。
                var currentIndex = Groups.IndexOf(existing);
                if (currentIndex != i && i < Groups.Count)
                {
                    Groups.Move(currentIndex, i);
                }
            }
        }

        return created;
    }

    /// <summary>切换某个组的选中节点，随后刷新以拿到内核的实际结果。</summary>
    public async Task SelectNodeAsync(string groupName, string nodeName)
    {
        try
        {
            await api.SelectProxyAsync(groupName, nodeName);

            // 切换后关闭旧连接，否则已建立的连接仍走旧节点。
            await api.CloseAllConnectionsAsync();
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = $"切换失败: {ex.Message}";
        }
    }

    /// <summary>对整组测延迟。</summary>
    public async Task TestGroupAsync(ProxyGroupViewModel group)
    {
        if (group.IsTesting)
        {
            return;
        }

        var verge = store.LoadVerge();
        group.IsTesting = true;

        // 让被测组的节点立刻进入「测试中」状态，否则整个过程没有任何反馈，
        // 用户会以为按钮点了没生效 —— 组大时这一等可能有十几秒。
        foreach (var node in group.Nodes)
        {
            node.BeginTesting();
        }

        try
        {
            var results = await api.TestGroupDelayAsync(
                group.Name, verge.LatencyTestUrl, verge.LatencyTimeout);

            ApplyDelayResults(results, group);
        }
        finally
        {
            group.IsTesting = false;
        }
    }

    /// <summary>
    /// 把延迟结果写回所有组。
    ///
    /// 同一个节点会同时出现在多个组里（HK-1 既在「自动选择」也在「HK自动选择」和
    /// GLOBAL），而延迟是节点自身的属性，跟它属于哪个组无关。只更新被测组的话，
    /// 其他组里同一个节点还显示旧值或「未测」，看上去像没生效。
    ///
    /// 没出现在结果里的节点只在**被测组内**才判定为不通 —— 其他组里的节点
    /// 这轮压根没被测，不能拿它们当失败处理。
    /// </summary>
    private void ApplyDelayResults(
        IReadOnlyDictionary<string, int> results, ProxyGroupViewModel testedGroup)
    {
        foreach (var group in Groups)
        {
            var isTestedGroup = ReferenceEquals(group, testedGroup);

            foreach (var node in group.Nodes)
            {
                if (results.TryGetValue(node.Name, out var delay))
                {
                    node.SetDelayResult(delay);
                }
                else if (isTestedGroup)
                {
                    // 内核只把测通的写进结果，被测组里没返回的就是不通。
                    node.SetDelayResult(0);
                }
                else
                {
                    // 其他组里未被本轮覆盖的节点，恢复到测试前的显示。
                    node.CancelTesting();
                }
            }
        }
    }
}

/// <summary>单个代理组。</summary>
public sealed partial class ProxyGroupViewModel : ObservableObject
{
    private readonly ProxyPageViewModel _parent;

    public ProxyGroupViewModel(
        ProxyNode group, Dictionary<string, ProxyNode> allProxies, ProxyPageViewModel parent)
    {
        _parent = parent;
        Name = group.Name;
        Update(group, allProxies);
    }

    public string Name { get; }

    [ObservableProperty]
    private string _type = string.Empty;

    /// <summary>当前选中的节点名。</summary>
    [ObservableProperty]
    private string _now = string.Empty;

    /// <summary>是否允许手动切换。URLTest/Fallback 等自动组为 false。</summary>
    [ObservableProperty]
    private bool _isSelectable;

    [ObservableProperty]
    private bool _isTesting;

    /// <summary>组是否展开。默认收起，节点多时列表才不会太长。</summary>
    [ObservableProperty]
    private bool _isExpanded;

    public ObservableCollection<ProxyNodeViewModel> Nodes { get; } = [];

    /// <summary>
    /// 供 UI 绑定的节点列表：收起时返回 null，展开时才给真正的集合。
    ///
    /// 代理页用 WrapPanel 排列节点，而 WrapPanel 不支持虚拟化 —— 一旦绑上
    /// ItemsSource，组里每个节点都会被实例化成一套 WPF 视觉元素。
    /// 93 个节点 × 32 个组意味着上千个按钮的视觉树，哪怕它们都是收起状态。
    /// 延后到展开时再绑，收起时 WPF 会把整棵子树释放掉。
    /// </summary>
    public ObservableCollection<ProxyNodeViewModel>? VisibleNodes => IsExpanded ? Nodes : null;

    public void Update(ProxyNode group, Dictionary<string, ProxyNode> allProxies)
    {
        Type = group.Type;
        Now = group.Now ?? string.Empty;
        IsSelectable = group.IsSelectable;

        var names = group.All ?? [];

        for (var i = Nodes.Count - 1; i >= 0; i--)
        {
            if (!names.Contains(Nodes[i].Name))
            {
                Nodes.RemoveAt(i);
            }
        }

        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            allProxies.TryGetValue(name, out var node);

            var existing = Nodes.FirstOrDefault(n => n.Name == name);
            if (existing is null)
            {
                Nodes.Insert(Math.Min(i, Nodes.Count), new ProxyNodeViewModel(name, node, this));
            }
            else
            {
                existing.ApplyNode(node);
                existing.RefreshSelected();
            }
        }
    }

    partial void OnNowChanged(string value)
    {
        foreach (var node in Nodes)
        {
            node.RefreshSelected();
        }
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(VisibleNodes));

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private Task TestDelay() => _parent.TestGroupAsync(this);

    internal Task SelectAsync(string nodeName) => _parent.SelectNodeAsync(Name, nodeName);
}

/// <summary>组内的单个候选节点。</summary>
public sealed partial class ProxyNodeViewModel : ObservableObject
{
    private readonly ProxyGroupViewModel _group;

    public ProxyNodeViewModel(string name, ProxyNode? node, ProxyGroupViewModel group)
    {
        Name = name;
        _group = group;
        ApplyNode(node);
    }

    public string Name { get; }

    /// <summary>协议类型，如 Vless / Hysteria2 / Tuic。嵌套组则是 Selector / URLTest。</summary>
    [ObservableProperty]
    private string _protocol = string.Empty;

    /// <summary>该节点是否支持 UDP。游戏和语音需要。</summary>
    [ObservableProperty]
    private bool _supportsUdp;

    [ObservableProperty]
    private int _delay;

    /// <summary>是否测过延迟。用来区分「还没测」和「测了但不通」。</summary>
    [ObservableProperty]
    private bool _tested;

    /// <summary>本节点正在测试中。测试期间显示占位符，让用户看到确实在跑。</summary>
    [ObservableProperty]
    private bool _isTesting;

    /// <summary>是否为所属组当前选中的节点。</summary>
    public bool IsSelected => _group.Now == Name;

    /// <summary>
    /// 延迟显示文本。未测显示 —，测过但不通显示 Error，
    /// 跟原版 Clash Verge 的表达保持一致。
    /// </summary>
    public string DelayText => IsTesting
        ? "···"
        : (Tested, Delay) switch
        {
            (false, <= 0) => "—",
            (true, <= 0) => "Error",
            _ => $"{Delay} ms",
        };

    /// <summary>按延迟分档，供 UI 上色：0=未测/测试中 1=快 2=中 3=慢/失败。</summary>
    public int DelayLevel => IsTesting
        ? 0
        : (Tested, Delay) switch
        {
            (false, <= 0) => 0,
            (true, <= 0) => 3,
            (_, < 200) => 1,
            (_, < 500) => 2,
            _ => 3,
        };

    /// <summary>进入测试中状态。</summary>
    internal void BeginTesting() => IsTesting = true;

    /// <summary>退出测试中状态，保留原有的延迟显示。</summary>
    internal void CancelTesting() => IsTesting = false;

    /// <summary>用接口返回的节点信息刷新协议、UDP、延迟。</summary>
    internal void ApplyNode(ProxyNode? node)
    {
        if (node is null)
        {
            return;
        }

        Protocol = node.Type;
        SupportsUdp = node.Udp;

        // 内核自己的健康检查也会写入 history，有记录就说明测过。
        if (node.History.Count > 0)
        {
            Tested = true;
            Delay = node.Delay;
        }
    }

    /// <summary>写入一次延迟测试结果。0 表示测了但不通。</summary>
    internal void SetDelayResult(int delay)
    {
        IsTesting = false;
        Tested = true;
        Delay = delay;
    }

    internal void RefreshSelected() => OnPropertyChanged(nameof(IsSelected));

    partial void OnDelayChanged(int value) => RefreshDelayText();

    partial void OnTestedChanged(bool value) => RefreshDelayText();

    partial void OnIsTestingChanged(bool value) => RefreshDelayText();

    private void RefreshDelayText()
    {
        OnPropertyChanged(nameof(DelayText));
        OnPropertyChanged(nameof(DelayLevel));
    }

    [RelayCommand]
    private Task Select() => _group.IsSelectable ? _group.SelectAsync(Name) : Task.CompletedTask;
}
