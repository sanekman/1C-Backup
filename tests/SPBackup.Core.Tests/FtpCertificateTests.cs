using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public class FtpCertificateTests
{
    [Fact]
    public void NameMismatchAndChainProblemsAreReportedTogether()
    {
        var message = FtpBackupStorage.CertificateError(SslPolicyErrors.RemoteCertificateNameMismatch
            | SslPolicyErrors.RemoteCertificateChainErrors,
            [new() { Status = X509ChainStatusFlags.NotTimeValid }, new() { Status = X509ChainStatusFlags.UntrustedRoot }]);
        Assert.Contains("DNS", message);
        Assert.Contains("NotTimeValid", message);
        Assert.Contains("UntrustedRoot", message);
    }
}
