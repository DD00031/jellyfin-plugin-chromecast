using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Discovery;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class ManualDevicesTests
{
    // As a Chromecast answers, shortened.
    private const string Encrypted = """{"device_info":{"manufacturer":"Google Inc.","model_name":"Google Nest Mini","ssdp_udn":"709804E8-4fe2-def3-cc24-0ec95f9c6312"},"name":"Speaker"}""";
    private const string Plain = """{"name":"TV","ssdp_udn":"fe643f27-f819-e98d-7540-ba59f5470fec","version":12}""";

    private static async Task<ManualDevice> LookUp(ManualDevices devices, string address = "10.0.0.5")
        => (await devices.LookUpAsync([address], CancellationToken.None)).Single();

    [Theory]
    [InlineData("192.168.8.50", true)]
    [InlineData("tv.example.ts.net", true)]
    [InlineData("chromecast", true)]
    [InlineData("192.168.8", false)]
    [InlineData("3232235777", false)]
    [InlineData("192.168.8.500", false)]
    [InlineData("192.168.8.50:8009", false)]
    [InlineData("http://192.168.8.50", false)]
    [InlineData("::1", false)]
    public void OnlyAddressesAndHostNamesAreValid(string address, bool valid)
        => Assert.Equal(valid, ManualDevices.IsValid(address));

    [Fact]
    public void BlanksAndDuplicatesAreIgnored()
    {
        Assert.Equal(["10.0.0.5", "tv"], ManualDevices.Clean([" 10.0.0.5", "", null, "10.0.0.5 ", "tv", "TV"]));
        Assert.Empty(ManualDevices.Clean(null));
    }

    // The id must equal the one from the search, or a Chromecast found both ways is listed twice.
    [Theory]
    [InlineData(Encrypted, "709804e84fe2def3cc240ec95f9c6312", "Speaker", "Google Nest Mini")]
    [InlineData(Plain, "fe643f27f819e98d7540ba59f5470fec", "TV", "Chromecast")]
    public async Task TheChromecastTellsWhoItIs(string json, string id, string name, string model)
    {
        var device = await LookUp(new ManualDevices(_ => true, _ => [json]));

        Assert.Equal(ManualDeviceState.Found, device.State);
        Assert.Equal(id, device.Receiver!.ExtraInformation["id"]);
        Assert.Equal(name, device.Receiver.Name);
        Assert.Equal(model, device.Receiver.Model);
        Assert.Equal("10.0.0.5", device.Receiver.DeviceUri.Host);
        Assert.Equal(8009, device.Receiver.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("""{"name":"Router"}""")]
    [InlineData("""{"name":5,"ssdp_udn":[]}""")]
    [InlineData("""{"name":"TV","ssdp_udn":"no-id"}""")]
    public void OtherAnswersAreNotAChromecast(string json) => Assert.Null(ManualDevices.Parse(json));

    [Fact]
    public async Task NothingIsFoundWhereNothingAnswers()
    {
        var devices = new ManualDevices(_ => false, _ => throw new InvalidOperationException("must not be asked"));

        Assert.Equal(ManualDeviceState.Unreachable, (await LookUp(devices)).State);
        Assert.Equal(ManualDeviceState.Invalid, (await LookUp(devices, "10.0.0")).State);
    }

    [Fact]
    public async Task AnAnswerThatGetsLostDoesNotChangeTheDevice()
    {
        IEnumerable<string> info = [Encrypted];
        var devices = new ManualDevices(_ => true, _ => info);
        await LookUp(devices);
        info = [];

        Assert.Equal("Speaker", (await LookUp(devices)).Receiver!.Name);
    }

    [Fact]
    public async Task AnotherChromecastAtTheAddressIsNoticed()
    {
        IEnumerable<string> info = [Encrypted];
        var devices = new ManualDevices(_ => true, _ => info);
        await LookUp(devices);
        info = [Plain];

        Assert.Equal("TV", (await LookUp(devices)).Receiver!.Name);
    }

    [Fact]
    public async Task WithoutInformationItGoesByItsAddressAndKeepsDoingSo()
    {
        IEnumerable<string> info = [];
        var devices = new ManualDevices(_ => true, _ => info);
        for (var i = 1; i < ManualDevices.AttemptsForInfo; i++)
        {
            Assert.Equal(ManualDeviceState.Unidentified, (await LookUp(devices)).State);
        }

        var first = (await LookUp(devices)).Receiver!;
        info = [Encrypted];
        var later = (await LookUp(devices)).Receiver!;

        Assert.Equal("10.0.0.5", first.Name);
        Assert.Equal(first.ExtraInformation["id"], later.ExtraInformation["id"]);
    }
}
