using System.Net;
using System.Text.RegularExpressions;
using ClashVerge.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClashVerge.Core.Services;

/// <summary>
/// 订阅的增删改查与更新。对应上游 src-tauri/src/config/profiles.rs
/// 与 cmd/profile.rs 中 import_profile / update_profile / delete_profile 等命令。
/// </summary>
public sealed partial class ProfileManager
{
    /// <summary>
    /// 默认 User-Agent。部分机场会按 UA 返回不同格式（Clash / Surge / V2Ray），
    /// 报成 clash-verge 才能拿到 Clash 格式的配置。
    /// </summary>
    private const string DefaultUserAgent = "clash-verge/v2.0.0";

    private readonly ILogger<ProfileManager> _logger;
    private readonly ConfigStore _store;
    private readonly ConfigGenerator _generator;
    private readonly HttpClient _http;

    public ProfileManager(
        ILogger<ProfileManager> logger,
        ConfigStore store,
        ConfigGenerator generator)
    {
        _logger = logger;
        _store = store;
        _generator = generator;
        _http = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            // 机场的订阅链接常有跳转，跟随即可。
            AllowAutoRedirect = true,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    public ProfilesConfig Load() => _store.LoadProfiles();

    /// <summary>取当前启用的订阅，没有则返回 null。</summary>
    public ProfileItem? GetCurrent()
    {
        var profiles = Load();
        return profiles.Items.FirstOrDefault(i => i.Uid == profiles.Current);
    }

    /// <summary>取当前启用订阅的文件路径，没有则返回 null。</summary>
    public string? GetCurrentPath()
    {
        var item = GetCurrent();
        return item is null || !File.Exists(item.AbsolutePath) ? null : item.AbsolutePath;
    }

    /// <summary>
    /// 从 URL 导入订阅。会下载内容、校验格式、落盘并写入索引。
    /// 首次导入时自动设为当前启用项。
    /// </summary>
    public async Task<ProfileItem> ImportFromUrlAsync(
        string url, string? name = null, CancellationToken ct = default)
    {
        var (content, extra, headerName) = await FetchAsync(url, ct);

        if (!_generator.Validate(content, out var error))
        {
            throw new InvalidOperationException($"订阅内容无效: {error}");
        }

        var item = new ProfileItem
        {
            Uid = NewUid(),
            Type = ProfileType.Remote,
            Name = name ?? headerName ?? DeriveNameFromUrl(url),
            Url = url,
            Extra = extra,
            Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Option = new ProfileOption { UserAgent = DefaultUserAgent },
        };
        item.File = $"{item.Uid}.yaml";

        AppPaths.EnsureCreated();
        await File.WriteAllTextAsync(item.AbsolutePath, content, ct);

        var profiles = Load();
        profiles.Items.Add(item);
        profiles.Current ??= item.Uid;
        _store.SaveProfiles(profiles);

        _logger.LogInformation("已导入订阅 {Name} ({Uid})", item.Name, item.Uid);
        return item;
    }

    /// <summary>从本地 YAML 文件导入。</summary>
    public async Task<ProfileItem> ImportFromFileAsync(string path, CancellationToken ct = default)
    {
        var content = await File.ReadAllTextAsync(path, ct);
        if (!_generator.Validate(content, out var error))
        {
            throw new InvalidOperationException($"配置无效: {error}");
        }

        var item = new ProfileItem
        {
            Uid = NewUid(),
            Type = ProfileType.Local,
            Name = Path.GetFileNameWithoutExtension(path),
            Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        item.File = $"{item.Uid}.yaml";

        AppPaths.EnsureCreated();
        await File.WriteAllTextAsync(item.AbsolutePath, content, ct);

        var profiles = Load();
        profiles.Items.Add(item);
        profiles.Current ??= item.Uid;
        _store.SaveProfiles(profiles);

        _logger.LogInformation("已导入本地配置 {Name}", item.Name);
        return item;
    }

    /// <summary>
    /// 重新拉取远程订阅。下载失败或内容无效时保留原文件，
    /// 不会把用户能用的配置覆盖成错误页。
    /// </summary>
    public async Task UpdateAsync(string uid, CancellationToken ct = default)
    {
        var profiles = Load();
        var item = profiles.Items.FirstOrDefault(i => i.Uid == uid)
            ?? throw new InvalidOperationException($"订阅不存在: {uid}");

        if (item.Type != ProfileType.Remote || string.IsNullOrEmpty(item.Url))
        {
            throw new InvalidOperationException("只有远程订阅可以更新");
        }

        var (content, extra, _) = await FetchAsync(item.Url, ct, item.Option?.UserAgent);
        if (!_generator.Validate(content, out var error))
        {
            throw new InvalidOperationException($"更新内容无效，已保留原配置: {error}");
        }

        await File.WriteAllTextAsync(item.AbsolutePath, content, ct);
        item.Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (extra is not null)
        {
            item.Extra = extra;
        }

        _store.SaveProfiles(profiles);
        _logger.LogInformation("已更新订阅 {Name}", item.Name);
    }

    /// <summary>删除订阅。若删的是当前启用项，自动切到列表里的第一条。</summary>
    public void Delete(string uid)
    {
        var profiles = Load();
        var item = profiles.Items.FirstOrDefault(i => i.Uid == uid);
        if (item is null)
        {
            return;
        }

        profiles.Items.Remove(item);
        if (profiles.Current == uid)
        {
            profiles.Current = profiles.Items.FirstOrDefault()?.Uid;
        }

        _store.SaveProfiles(profiles);

        try
        {
            if (File.Exists(item.AbsolutePath))
            {
                File.Delete(item.AbsolutePath);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning("删除订阅文件失败: {Message}", ex.Message);
        }

        _logger.LogInformation("已删除订阅 {Name}", item.Name);
    }

    /// <summary>切换当前启用的订阅。</summary>
    public void SetCurrent(string uid)
    {
        var profiles = Load();
        if (profiles.Items.All(i => i.Uid != uid))
        {
            throw new InvalidOperationException($"订阅不存在: {uid}");
        }

        profiles.Current = uid;
        _store.SaveProfiles(profiles);
    }

    /// <summary>下载订阅内容，并解析机场返回的流量信息。</summary>
    private async Task<(string Content, ProfileExtra? Extra, string? Name)> FetchAsync(
        string url, CancellationToken ct, string? userAgent = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(userAgent ?? DefaultUserAgent);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsStringAsync(ct);

        ProfileExtra? extra = null;
        if (response.Headers.TryGetValues("subscription-userinfo", out var infoValues))
        {
            extra = ParseUserInfo(string.Join(";", infoValues));
        }

        // 机场常用 Content-Disposition 的 filename 带出订阅名。
        var name = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');

        return (content, extra, string.IsNullOrWhiteSpace(name) ? null : name);
    }

    /// <summary>
    /// 解析 subscription-userinfo 响应头。
    /// 格式：<c>upload=1234; download=5678; total=100000; expire=1700000000</c>
    /// </summary>
    internal static ProfileExtra? ParseUserInfo(string raw)
    {
        var matches = UserInfoRegex().Matches(raw);
        if (matches.Count == 0)
        {
            return null;
        }

        var extra = new ProfileExtra();
        foreach (Match m in matches)
        {
            if (!long.TryParse(m.Groups[2].Value, out var value))
            {
                continue;
            }

            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "upload": extra.Upload = value; break;
                case "download": extra.Download = value; break;
                case "total": extra.Total = value; break;
                case "expire": extra.Expire = value; break;
            }
        }

        return extra;
    }

    private static string DeriveNameFromUrl(string url)
    {
        try
        {
            return new Uri(url).Host;
        }
        catch (UriFormatException)
        {
            return "订阅";
        }
    }

    private static string NewUid() =>
        $"p{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}{Random.Shared.Next(0x1000, 0xffff):x}";

    [GeneratedRegex(@"(\w+)\s*=\s*(\d+)")]
    private static partial Regex UserInfoRegex();
}
