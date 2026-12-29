using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Watcher.Uploader.Tests;

public class AgentTlsTests
{
    [Fact]
    public void FreshWindowsHandshakesPreserveDefaultValidationAndPooling()
    {
        using var handler = AgentTls.CreateHandler();
        Assert.Equal(!OperatingSystem.IsWindows(), handler.SslOptions.AllowTlsResume);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.NotEqual(TimeSpan.Zero, handler.PooledConnectionLifetime);
        using var client = AgentTls.CreateClient(TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(20), client.Timeout);
    }

    [Fact]
    public void PackageDownloadsRetainRevocationAndRedirectChecks()
    {
        using var handler = AgentTls.PackageHandler();
        Assert.Equal(!OperatingSystem.IsWindows(), handler.SslOptions.AllowTlsResume);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(X509RevocationMode.Online, handler.SslOptions.CertificateRevocationCheckMode);
        var validate = Assert.IsType<RemoteCertificateValidationCallback>(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.False(validate(handler, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
    }
}
