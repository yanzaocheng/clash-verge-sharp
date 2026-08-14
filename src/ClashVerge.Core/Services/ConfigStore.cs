using System.Security.Cryptography;
using ClashVerge.Core.Models;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ClashVerge.Core.Services;

/// <summary>
/// verge.yaml 与 profiles.yaml 的读写。
/// 写入用「临时文件 + 替换」，避免进程在写一半时被杀导致配置损坏。
/// </summary>
public sealed class ConfigStore(ILogger<ConfigStore> logger)
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .WithNamingConvention(NullNamingConvention.Instance)
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    private readonly Lock _writeLock = new();

    /// <summary>读取应用配置。文件缺失或损坏时返回默认配置并补齐密钥。</summary>
    public VergeConfig LoadVerge()
    {
        var config = Load<VergeConfig>(AppPaths.VergeConfigPath) ?? new VergeConfig();

        // 首次启动生成外部控制密钥，避免本机其他程序无凭据操作内核。
        if (string.IsNullOrEmpty(config.ControllerSecret))
        {
            config.ControllerSecret = GenerateSecret();
            SaveVerge(config);
        }

        return config;
    }

    public void SaveVerge(VergeConfig config) => Save(AppPaths.VergeConfigPath, config);

    public ProfilesConfig LoadProfiles() =>
        Load<ProfilesConfig>(AppPaths.ProfilesConfigPath) ?? new ProfilesConfig();

    public void SaveProfiles(ProfilesConfig config) => Save(AppPaths.ProfilesConfigPath, config);

    private T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return Deserializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or IOException)
        {
            logger.LogError("读取 {Path} 失败，将使用默认值: {Message}", path, ex.Message);
            return null;
        }
    }

    private void Save<T>(string path, T value)
    {
        lock (_writeLock)
        {
            try
            {
                var temp = path + ".tmp";
                File.WriteAllText(temp, Serializer.Serialize(value));
                File.Move(temp, path, overwrite: true);
            }
            catch (IOException ex)
            {
                logger.LogError("写入 {Path} 失败: {Message}", path, ex.Message);
            }
        }
    }

    /// <summary>生成 32 字符的十六进制随机密钥。</summary>
    private static string GenerateSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
