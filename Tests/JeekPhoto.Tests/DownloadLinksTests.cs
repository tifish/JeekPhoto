using System.Net;
using System.Text.Json.Nodes;
using JeekPhoto.Core.Security;

namespace JeekPhoto.Tests;

public class DownloadLinksTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("::ffff:192.168.1.20", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("14.20.207.219", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2001:db8::1", false)]
    public void Only_home_network_addresses_are_local(string address, bool local) =>
        Assert.Equal(local, DownloadLinks.IsLocal(IPAddress.Parse(address)));

    [Fact]
    public void Links_work_until_they_expire_and_survive_a_restart_without_storing_the_link()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "DownloadLinks.json");
            var link = new DownloadLinks(file).Create();

            Assert.True(new DownloadLinks(file).IsValid(link.Token));
            Assert.False(new DownloadLinks(file).IsValid(link.Token + "x"));
            Assert.False(new DownloadLinks(file).IsValid(""));
            Assert.DoesNotContain(link.Token, File.ReadAllText(file));
            Assert.InRange(link.ExpiresAt - DateTimeOffset.Now, TimeSpan.FromHours(23.9), DownloadLinks.Lifetime);

            // An expired entry no longer opens the page.
            var root = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            foreach (var key in root.Select(kv => kv.Key).ToList())
                root[key] = "2000-01-01T00:00:00+00:00";
            File.WriteAllText(file, root.ToJsonString());
            Assert.False(new DownloadLinks(file).IsValid(link.Token));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
