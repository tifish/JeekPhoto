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
}
