using System.Text.Json;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Infrastructure.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Tests.Configuration;

public sealed class PortalProfileSerializationTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static PortalProfile CreateProfile() => new(
        PortalProfile.CurrentVersion,
        PortalProtocol.HttpForm,
        new Uri("http://2.2.2.2/eportal/portal/login"),
        "POST",
        PortalBodyFormat.FormUrlEncoded,
        [
            new PortalField("userAccount", PortalValueSource.Username),
            new PortalField("userPassword", PortalValueSource.Password, EncryptorId: "none"),
            new PortalField("wlanuserip", PortalValueSource.ClientIp),
            new PortalField("nasip", PortalValueSource.Constant, "10.0.0.1")
        ],
        new PortalSuccessRule(PortalSuccessKind.Status, ExpectedStatus: 302),
        new PortalCrypto(PortalCrypto.None),
        [new Uri("http://2.2.2.2/")]);

    private static RecordedClickSequence CreateSequence(PortalProfile? profile) => new(
        1,
        new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero),
        new(new(LocatorStrategy.Label, "账号"), new(LocatorStrategy.Label, "密码")),
        [new RecordedClickStep(1, "page-1", "http://2.2.2.2", new(LocatorStrategy.Text, "登录"), "登录")],
        profile);

    [Fact]
    public void Profile_RoundTripsThroughJson()
    {
        var json = JsonSerializer.Serialize(CreateProfile(), Options);
        var restored = JsonSerializer.Deserialize<PortalProfile>(json, Options);

        Assert.NotNull(restored);
        Assert.Equal(PortalProtocol.HttpForm, restored.Protocol);
        Assert.Equal("POST", restored.Method);
        Assert.Equal(new Uri("http://2.2.2.2/eportal/portal/login"), restored.LoginUri);
        Assert.Equal([PortalValueSource.Username, PortalValueSource.Password, PortalValueSource.ClientIp, PortalValueSource.Constant],
            restored.Fields.Select(field => field.Source));
        Assert.Equal("10.0.0.1", restored.Fields[3].ConstantValue);
        Assert.Equal(302, restored.SuccessRule.ExpectedStatus);
        Assert.Equal(PortalCrypto.None, restored.Crypto?.Kind);
        Assert.Single(restored.WarmupUris!);
    }

    [Fact]
    public void Sequence_CarriesProfile_AndOldJsonWithoutProfileStillLoads()
    {
        var withProfile = JsonSerializer.Serialize(CreateSequence(CreateProfile()), Options);
        Assert.Contains("\"profile\"", withProfile, StringComparison.Ordinal);

        var withoutProfile = JsonSerializer.Serialize(CreateSequence(null), Options);
        var restored = JsonSerializer.Deserialize<RecordedClickSequence>(withoutProfile, Options);

        Assert.NotNull(restored);
        Assert.Null(restored.Profile);
        Assert.Single(restored.Clicks);
    }

    [Fact]
    public void Validate_RejectsProfileWithoutPasswordField()
    {
        var profile = CreateProfile() with
        {
            Fields =
            [
                new PortalField("userAccount", PortalValueSource.Username),
                new PortalField("wlanuserip", PortalValueSource.ClientIp)
            ]
        };

        Assert.Contains(profile.Validate(), error => error.Contains("密码字段", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RejectsNonHttpLoginUri()
    {
        var profile = CreateProfile() with { LoginUri = new Uri("file:///c:/portal.html") };
        Assert.Contains(profile.Validate(), error => error.Contains("HTTP", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_AcceptsWellFormedProfile()
    {
        Assert.Empty(CreateProfile().Validate());
        Assert.True(CreateProfile().HasCredentialFields);
    }

    [Fact]
    public void EffectiveAuthenticationMode_FallsBackToBrowser_WhenHttpModeHasNoProfile()
    {
        var settings = AppSettings.CreateDefault() with
        {
            TargetSsid = "CAMPUS",
            PortalUri = new Uri("http://2.2.2.2"),
            AuthenticationMode = PortalMode.Http
        };

        Assert.False(settings.HasPortalProfile);
        Assert.Equal(PortalMode.Browser, settings.EffectiveAuthenticationMode);

        var withProfile = settings with { RecordedSequence = CreateSequence(CreateProfile()) };
        Assert.True(withProfile.HasPortalProfile);
        Assert.Equal(PortalMode.Http, withProfile.EffectiveAuthenticationMode);
    }

    /// <summary>测试临时目录固定在测试输出目录内（工作区），不使用 %TEMP%，避免往系统盘写垃圾。</summary>
    private static string CreateTempRoot()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "portal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public async Task SettingsStore_MigratesSchema7To8_AsAutoMode()
    {
        var root = CreateTempRoot();
        try
        {
            var legacy = BuildLegacySettingsJson(schemaVersion: 7);
            await File.WriteAllTextAsync(Path.Combine(root, "settings.json"), legacy);

            var store = new JsonSettingsStore(root);
            var loaded = await store.LoadAsync(CancellationToken.None);

            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal(PortalMode.Auto, loaded.AuthenticationMode);
            Assert.Null(loaded.RecordedSequence?.Profile);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task SettingsStore_RoundTripsAuthenticationMode()
    {
        var root = CreateTempRoot();
        try
        {
            var store = new JsonSettingsStore(root);
            var settings = AppSettings.CreateDefault() with
            {
                AuthenticationMode = PortalMode.Http,
                RecordedSequence = CreateSequence(CreateProfile())
            };

            await store.SaveAsync(settings, CancellationToken.None);
            var loaded = await store.LoadAsync(CancellationToken.None);

            Assert.Equal(PortalMode.Http, loaded.AuthenticationMode);
            Assert.Equal(PortalProtocol.HttpForm, loaded.RecordedSequence?.Profile?.Protocol);
            Assert.True(loaded.HasPortalProfile);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>构造一份 schema 7 时代的真实形状配置：没有 authenticationMode 字段。</summary>
    private static string BuildLegacySettingsJson(int schemaVersion)
    {
        var json = JsonSerializer.Serialize(AppSettings.CreateDefault(), Options);
        using var document = JsonDocument.Parse(json);
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
            properties[property.Name] = property.Value.Clone();
        properties.Remove("authenticationMode");
        properties["schemaVersion"] = JsonSerializer.SerializeToElement(schemaVersion);
        properties["retryInterval"] = JsonSerializer.SerializeToElement("00:00:10");
        properties["networkCheckInterval"] = JsonSerializer.SerializeToElement("00:00:15");
        properties["probeTimeout"] = JsonSerializer.SerializeToElement("00:00:08");
        properties["authenticationTimeout"] = JsonSerializer.SerializeToElement("00:00:45");
        properties["recordedSequence"] = JsonSerializer.SerializeToElement<object?>(null);
        return JsonSerializer.Serialize(properties, Options);
    }
}
