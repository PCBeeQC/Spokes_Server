using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Maintenance.Destinations;

namespace Spokes_Server.Tests.Core.Security;

public class SafeExternalHttpHandlerTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.53")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("fe80::1")]
    public async Task ConnectSafeExternalTcpSocketAsync_RejectsNonPublicLiteralIpAddresses(string ipHost)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SafeExternalHttpHandler.ConnectSafeExternalTcpSocketAsync(ipHost, 993));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST.")]
    [InlineData("mail.localhost")]
    [InlineData("printer.local")]
    [InlineData("smtp.internal")]
    [InlineData("metadata.google.internal")]
    [InlineData("host.docker.internal")]
    [InlineData("router.home.arpa")]
    public async Task ConnectSafeExternalTcpSocketAsync_RejectsBlockedHostnames(string host)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SafeExternalHttpHandler.ConnectSafeExternalTcpSocketAsync(host, 587));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public async Task ConnectSafeExternalTcpSocketAsync_RejectsInvalidPorts(int invalidPort)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SafeExternalHttpHandler.ConnectSafeExternalTcpSocketAsync("8.8.8.8", invalidPort));
    }

    [Theory]
    [InlineData("64:ff9b::169.254.169.254")]
    [InlineData("64:ff9b:1::127.0.0.1")]
    [InlineData("::ffff:0:127.0.0.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("2002:7f00:0001::1")]
    public void SafeExternalHttpPolicy_BlocksIpv6TransitionPrefixesAcrossAllPolicies(string ipv6Literal)
    {
        var ip = IPAddress.Parse(ipv6Literal);
        Assert.False(SafeExternalHttpHandler.IsPublicIpAddress(ip));
        Assert.True(SafeExternalHttpPolicy.IsPermanentlyBlockedIp(ip));
        Assert.False(SafeExternalHttpPolicy.StrictPublic.IsIpAddressAllowed(ip));
        Assert.False(SafeExternalHttpPolicy.AllowPrivateLanNoLoopback.IsIpAddressAllowed(ip));
        var permissive = new SafeExternalHttpPolicy(allowPrivateNetworkTargets: true, allowedLocalTargets: [ipv6Literal]);
        Assert.False(permissive.IsIpAddressAllowed(ip));
    }

    [Fact]
    public void SafeExternalHttpPolicy_WildcardLanAllowlist_DoesNotPermitLoopback()
    {
        var policy = new SafeExternalHttpPolicy(allowPrivateNetworkTargets: true, allowedLocalTargets: ["*.corp.local"]);
        Assert.False(policy.IsIpAddressAllowed(IPAddress.Loopback, "evil.corp.local"));
        Assert.False(policy.IsIpAddressAllowed(IPAddress.IPv6Loopback, "evil.corp.local"));
        Assert.True(policy.IsIpAddressAllowed(IPAddress.Parse("192.168.10.20"), "nas.corp.local"));

        var explicitLoopback = new SafeExternalHttpPolicy(allowPrivateNetworkTargets: true, allowedLocalTargets: ["127.0.0.1"]);
        Assert.True(explicitLoopback.IsIpAddressAllowed(IPAddress.Loopback, "127.0.0.1"));
    }

    [Fact]
    public async Task SafeExternalHttpHandler_PublicTargetRedirectToPrivateOrHttpDowngrade_IsBlocked()
    {
        var allowLocalPolicy = new SafeExternalHttpPolicy(allowPrivateNetworkTargets: true, allowedLocalTargets: []);
        var stubRedirectToLan = new StubRedirectHandler(new Uri("http://192.168.1.50/secret"));
        using var handlerLan = new SafeExternalHttpHandler(stubRedirectToLan, maxRedirects: 2, requireHttps: false, allowRedirects: true, policy: allowLocalPolicy);
        using var clientLan = new HttpClient(handlerLan);

        await Assert.ThrowsAsync<HttpRequestException>(() => clientLan.GetAsync("https://public.example.test/start"));

        var stubDowngrade = new StubRedirectHandler(new Uri("http://public.example.test/downgrade"));
        using var handlerHttps = new SafeExternalHttpHandler(stubDowngrade, maxRedirects: 2, requireHttps: true, allowRedirects: true, policy: SafeExternalHttpPolicy.StrictPublic);
        using var clientHttps = new HttpClient(handlerHttps);

        await Assert.ThrowsAsync<HttpRequestException>(() => clientHttps.GetAsync("https://public.example.test/start"));
    }

    [Fact]
    public void BackupProviders_BlockCloudMetadataAndLoopback_WhileAllowingLanNas()
    {
        Assert.False(WebDavBackupProvider.TryParseConfiguredBaseUri("http://169.254.169.254/latest/meta-data", out _));
        Assert.False(WebDavBackupProvider.TryParseConfiguredBaseUri("http://127.0.0.1:8080/dav", out _));
        Assert.False(WebDavBackupProvider.TryParseConfiguredBaseUri("http://metadata.google.internal/", out _));
        Assert.True(WebDavBackupProvider.TryParseConfiguredBaseUri("http://192.168.1.50:5005/backups", out _));

        Assert.False(S3BackupProvider.IsSafeEndpointUrl("http://169.254.169.254", out _));
        Assert.False(S3BackupProvider.IsSafeEndpointUrl("http://127.0.0.1:9000", out _));
        Assert.True(S3BackupProvider.IsSafeEndpointUrl("http://192.168.1.50:9000", out _));

        Assert.False(SftpBackupProvider.IsSafeTargetHost("169.254.169.254"));
        Assert.False(SftpBackupProvider.IsSafeTargetHost("127.0.0.1"));
        Assert.False(SftpBackupProvider.IsSafeTargetHost("localhost"));
        Assert.True(SftpBackupProvider.IsSafeTargetHost("192.168.1.50"));
    }

    private sealed class StubRedirectHandler(Uri redirectTarget) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = redirectTarget;
            return Task.FromResult(resp);
        }
    }
}
