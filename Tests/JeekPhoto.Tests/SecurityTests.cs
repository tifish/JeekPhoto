using JeekPhoto.Core.Security;

namespace JeekPhoto.Tests;

public class SecurityTests
{
    [Fact]
    public void Bans_an_address_after_repeated_pairing_failures()
    {
        var guard = new AccessGuard();
        for (var i = 0; i < AccessGuard.MaxPairingFailures - 1; i++)
            guard.PairingFailed("203.0.113.7");
        Assert.False(guard.IsBanned("203.0.113.7"));
        guard.PairingFailed("203.0.113.7");
        Assert.True(guard.IsBanned("203.0.113.7"));
        Assert.False(guard.IsBanned("203.0.113.8"));
    }

    [Fact]
    public void Never_bans_loopback()
    {
        var guard = new AccessGuard();
        for (var i = 0; i < 100; i++)
            guard.PairingFailed("127.0.0.1");
        Assert.False(guard.IsBanned("127.0.0.1"));
    }

    [Fact]
    public void Pairing_codes_work_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-devices-{Guid.NewGuid():N}.json");
        try
        {
            var devices = new DeviceStore(path);
            var pairing = new PairingService(devices);
            var offer = pairing.CreateOffer("Server", ["photo.example.com:52443"], "ABCD");
            var code = System.Web.HttpUtility.ParseQueryString(new Uri(offer.Uri).Query)["c"]!;

            Assert.Null(pairing.Redeem("wrong", "Phone"));
            var paired = pairing.Redeem(code, "Phone");
            Assert.NotNull(paired);
            Assert.Null(pairing.Redeem(code, "Phone again"));

            Assert.NotNull(devices.Authenticate(paired.Value.Token, "198.51.100.1"));
            Assert.DoesNotContain(paired.Value.Token, File.ReadAllText(path));

            var reloaded = new DeviceStore(path);
            Assert.NotNull(reloaded.Authenticate(paired.Value.Token, null));
            Assert.True(reloaded.Revoke(paired.Value.Device.Id));
            Assert.Null(reloaded.Authenticate(paired.Value.Token, null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("192.168.1.10:52443", true)]
    [InlineData("10.0.2.2:52443", true)]
    [InlineData("172.16.0.5:52443", true)]
    [InlineData("172.31.255.1:52443", true)]
    [InlineData("127.0.0.1:52443", true)]
    [InlineData("localhost:52443", true)]
    [InlineData("nas.local:52443", true)]
    [InlineData("[::1]:52443", true)]
    [InlineData("[fe80::1]:52443", true)]
    [InlineData("[fd12:3456::1]:52443", true)]
    [InlineData("172.32.0.1:52443", false)]
    [InlineData("8.8.8.8:52443", false)]
    [InlineData("photo.example.com:52443", false)]
    public void Classifies_lan_and_public_hosts(string host, bool expectedLan)
    {
        Assert.Equal(expectedLan, PairingService.IsLanHost(host));
        Assert.Equal(expectedLan, JeekPhoto.Client.Remote.ServerConnection.IsLanHost(host));
    }

    [Fact]
    public void Pairing_offer_lists_lan_hosts_before_public_host()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jeekphoto-devices-{Guid.NewGuid():N}.json");
        try
        {
            var pairing = new PairingService(new DeviceStore(path));
            var offer = pairing.CreateOffer("Server", ["photo.example.com:52443", "192.168.1.20:52443", "10.0.0.5:52443"], "ABCD");

            Assert.Equal(["192.168.1.20:52443", "10.0.0.5:52443", "photo.example.com:52443"], offer.Hosts);
            Assert.Equal(["192.168.1.20:52443", "10.0.0.5:52443"], offer.LanHosts);
            Assert.Equal("photo.example.com:52443", offer.PublicHost);

            var query = System.Web.HttpUtility.ParseQueryString(new Uri(offer.Uri).Query);
            Assert.Equal("192.168.1.20:52443,10.0.0.5:52443,photo.example.com:52443", query["h"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Configured_lan_host_overrides_auto_detected_lan_addresses()
    {
        var settings = new JeekPhoto.Core.ServerSettings
        {
            LanHost = "192.168.1.88, 10.0.0.9:52999",
            PublicHost = "photo.example.com",
            PublicPort = 54443,
        };
        var addresses = PairingService.GetAddresses(settings, 52443);

        Assert.Equal(["192.168.1.88:52443", "10.0.0.9:52999"], addresses.LanHosts);
        Assert.Equal("photo.example.com:54443", addresses.PublicHost);
        Assert.Equal(["192.168.1.88:52443", "10.0.0.9:52999", "photo.example.com:54443"], addresses.AllHosts);
        Assert.True(PairingService.TryValidateConfiguredLanHosts(settings.LanHost, out _));
        Assert.False(PairingService.TryValidateConfiguredLanHosts("192.168.1.88:99999", out _));
    }
}
