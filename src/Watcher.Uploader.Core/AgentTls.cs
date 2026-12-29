using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Watcher.Uploader;

public static class AgentTls
{
    // После ротации короткоживущего сертификата Caddy Schannel может
    // возобновить TLS со старым сертификатом. Оставляем пул HTTP-соединений,
    // но для каждого нового соединения Windows запрашиваем полный handshake.
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        SslOptions = { AllowTlsResume = !OperatingSystem.IsWindows() }
    };

    public static HttpClient CreateClient(TimeSpan timeout) => new(CreateHandler()) { Timeout = timeout };

    public static SocketsHttpHandler PackageHandler()
    {
        var handler = CreateHandler();
        handler.AllowAutoRedirect = false;
        handler.SslOptions.CertificateRevocationCheckMode = X509RevocationMode.Online;
        handler.SslOptions.RemoteCertificateValidationCallback = ValidateCertificate;
        return handler;
    }

    private static bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null || chain is null) return false;
        bool publishesRevocation = chain.ChainElements.Cast<X509ChainElement>().Any(element =>
            element.Certificate.Extensions.Cast<X509Extension>().Any(extension => extension.Oid?.Value is "2.5.29.31" or "1.3.6.1.5.5.7.1.1"));
        return AllowsUnpublishedRevocation(errors, chain.ChainStatus.Select(status => status.Status), publishesRevocation);
    }

    // Внутренний Caddy CA не публикует CRL/OCSP. Доверие, срок, имя и известный
    // отзыв по-прежнему обязательны; игнорируется только отсутствие публикации.
    public static bool AllowsUnpublishedRevocation(SslPolicyErrors errors, IEnumerable<X509ChainStatusFlags> statuses, bool publishesRevocation)
    {
        const X509ChainStatusFlags missing = X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
        var values = statuses.ToArray();
        return errors == SslPolicyErrors.RemoteCertificateChainErrors && !publishesRevocation && values.Length > 0
            && values.Any(status => (status & missing) != 0) && values.All(status => (status & ~missing) == 0);
    }
}
