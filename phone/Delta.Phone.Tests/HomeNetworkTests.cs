using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

public class HomeNetworkTests
{
    [Theory]
    [InlineData("https://delta.example.com")]
    [InlineData("https://203.0.113.7:5180")]
    [InlineData("http://192.168.1.20:5180")]
    [InlineData("http://10.0.0.5:5180")]
    [InlineData("http://172.20.1.1:5180")]
    [InlineData("http://100.101.102.103:5180")]
    [InlineData("http://169.254.10.10")]
    [InlineData("http://127.0.0.1:5180")]
    [InlineData("http://[fd12:3456::1]:5180")]
    [InlineData("http://[fe80::1]:5180")]
    [InlineData("http://deltaserver:5180")]
    [InlineData("http://delta.local:5180")]
    [InlineData("http://delta.home.arpa")]
    [InlineData("http://delta.tail1234.ts.net")]
    public void HttpsAnywhereAndPlainHttpAtHome(string url) => Assert.True(HomeNetwork.MayUse(url));

    [Theory]
    [InlineData("http://delta.example.com")]
    [InlineData("http://203.0.113.7:5180")]
    [InlineData("http://172.32.0.1")]
    [InlineData("http://100.128.0.1")]
    [InlineData("http://[2001:db8::1]")]
    [InlineData("ftp://192.168.1.20")]
    [InlineData("delta.example.com")]
    [InlineData("")]
    [InlineData(null)]
    public void NotPlainHttpOverTheInternet(string? url) => Assert.False(HomeNetwork.MayUse(url));

    [Fact]
    public void SaysWhatsWrong()
    {
        Assert.Null(HomeNetwork.Problem("", "Home address"));
        Assert.Null(HomeNetwork.Problem("http://192.168.1.20:5180", "Home address"));
        Assert.Contains("home network", HomeNetwork.Problem("http://delta.example.com", "Internet address"));
        Assert.Contains("isn't an address", HomeNetwork.Problem("delta", "Internet address"));
    }
}
