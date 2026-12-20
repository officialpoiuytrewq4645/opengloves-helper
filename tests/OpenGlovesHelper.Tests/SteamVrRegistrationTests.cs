using System;
using System.IO;
using System.Text.Json.Nodes;
using OpenGlovesHelper.Core.SteamVr;
using Xunit;

namespace OpenGlovesHelper.Tests;

/// <summary>The installer's SteamVR file edits, on temporary copies.</summary>
public class SteamVrRegistrationTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vrreg-test-" + Guid.NewGuid().ToString("N"));

    public SteamVrRegistrationTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch { /* temp */ }
    }

    private string PathsFile(string externalDrivers) => Write("openvrpaths.vrpath",
        $$"""{ "config": ["C:\\Program Files (x86)\\Steam\\config"], "external_drivers": {{externalDrivers}}, "jsonid": "vrpathreg", "runtime": ["C:\\SteamVR"], "version": 1 }""");

    private string Write(string name, string content)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static JsonArray Drivers(string pathsFile) => (JsonArray)JsonNode.Parse(File.ReadAllText(pathsFile))!["external_drivers"]!;

    [Fact]
    public void RegistersOnceAndReplacesAnOlderInstallOfTheSameDriver()
    {
        string paths = PathsFile("""["D:\\Old\\driver\\opengloves_helper", "E:\\Other\\some_driver"]""");
        SteamVrRegistration.RegisterDriver(@"C:\Apps\OpenGloves Helper\driver\opengloves_helper", paths);
        SteamVrRegistration.RegisterDriver(@"C:\Apps\OpenGloves Helper\driver\opengloves_helper\", paths);

        var drivers = Drivers(paths);
        Assert.Equal(2, drivers.Count);
        Assert.Contains(drivers, node => node!.GetValue<string>() == @"E:\Other\some_driver");
        Assert.Contains(drivers, node => node!.GetValue<string>() == @"C:\Apps\OpenGloves Helper\driver\opengloves_helper");
        // the rest of the file survives
        Assert.Equal("vrpathreg", JsonNode.Parse(File.ReadAllText(paths))!["jsonid"]!.GetValue<string>());
    }

    [Fact]
    public void RegistersWhenThereAreNoExternalDriversYet()
    {
        string paths = Write("openvrpaths.vrpath", """{ "runtime": ["C:\\SteamVR"], "version": 1 }""");
        SteamVrRegistration.RegisterDriver(@"C:\Apps\driver\opengloves_helper", paths);
        Assert.Single(Drivers(paths));
    }

    [Fact]
    public void UnregisterRemovesOnlyThatFolder()
    {
        string paths = PathsFile("""["C:\\Apps\\driver\\opengloves_helper", "E:\\Other\\some_driver"]""");
        SteamVrRegistration.UnregisterDriver(@"c:\apps\driver\opengloves_helper\", paths);
        var drivers = Drivers(paths);
        Assert.Single(drivers);
        Assert.Equal(@"E:\Other\some_driver", drivers[0]!.GetValue<string>());
    }

    [Fact]
    public void MissingPathsFileIsExplainedNotCreated()
    {
        string missing = Path.Combine(_folder, "nope.vrpath");
        Assert.Contains("start SteamVR once", SteamVrRegistration.RegisterDriver(@"C:\Apps\driver\opengloves_helper", missing));
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public void DisablesSteamOpenGlovesAndKeepsOtherSettings()
    {
        string settings = Write("steamvr.vrsettings", """{ "steamvr": { "supersampleScale": 1.5 }, "driver_opengloves": { "enable": true, "left_enabled": true } }""");
        SteamVrRegistration.DisableSteamOpenGloves(settings);
        var root = JsonNode.Parse(File.ReadAllText(settings))!;
        Assert.False(root["driver_opengloves"]!["enable"]!.GetValue<bool>());
        Assert.True(root["driver_opengloves"]!["left_enabled"]!.GetValue<bool>());
        Assert.Equal(1.5, root["steamvr"]!["supersampleScale"]!.GetValue<double>());
    }

    [Fact]
    public void DisableAddsTheSectionWhenMissing()
    {
        string settings = Write("steamvr.vrsettings", """{ "steamvr": {} }""");
        SteamVrRegistration.DisableSteamOpenGloves(settings);
        Assert.False(JsonNode.Parse(File.ReadAllText(settings))!["driver_opengloves"]!["enable"]!.GetValue<bool>());
    }
}
