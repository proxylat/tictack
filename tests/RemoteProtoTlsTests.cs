using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Xunit;

namespace TicTack.Tests
{
    public class RemoteProtoTlsTests
    {
        [Fact]
        public async Task DefaultServer_NegotiatesTls13_AndRejectsTls12OnlyClient()
        {
            // Windows Server 2025 reports MLDsa.IsSupported but SChannel aborts ML-DSA-87 TLS 1.3 with EOF.
            if (OperatingSystem.IsWindows() || !MLDsa.IsSupported) return;
            using var cert = RemoteProto.CreateEphemeralCert();
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = (SslStream)RemoteProto.WrapServerTls(s, cert); Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol); },
                c => { using var ssl = (SslStream)RemoteProto.WrapClientTls(c, "127.0.0.1"); Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol); });
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => Assert.ThrowsAny<Exception>(() => RemoteProto.WrapServerTls(s, cert)),
                c => { using var raw = new SslStream(c, false, (_, x, _, _) => x is not null); Assert.ThrowsAny<Exception>(() => raw.AuthenticateAsClient("127.0.0.1", null, SslProtocols.Tls12, false)); });
        }

        [Fact]
        public async Task EcdsaP384Override_NegotiatesTls13_AndRejectsTls12OnlyClient()
        {
            var opts = new RemoteTlsOptions(UseRsa4096: false, AllowTls12: false, UseEcdsaP384: true);
            using var cert = RemoteProto.CreateEphemeralCert(opts);
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = (SslStream)RemoteProto.WrapServerTls(s, cert, opts); Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol); },
                c => { using var ssl = (SslStream)RemoteProto.WrapClientTls(c, "127.0.0.1", opts); Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol); });
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => Assert.ThrowsAny<Exception>(() => RemoteProto.WrapServerTls(s, cert, opts)),
                c => { using var raw = new SslStream(c, false, (_, x, _, _) => x is not null); Assert.ThrowsAny<Exception>(() => raw.AuthenticateAsClient("127.0.0.1", null, SslProtocols.Tls12, false)); });
        }

        [Fact]
        public async Task Tls12Override_WithRsaOverride_AllowsTls12Client()
        {
            var opts = new RemoteTlsOptions(true, true);
            using var cert = RemoteProto.CreateEphemeralCert(opts);
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = (SslStream)RemoteProto.WrapServerTls(s, cert, opts); Assert.Equal(SslProtocols.Tls12, ssl.SslProtocol); },
                c => { using var raw = new SslStream(c, false, (_, x, _, _) => x is not null); raw.AuthenticateAsClient("127.0.0.1", null, SslProtocols.Tls12, false); Assert.Equal(SslProtocols.Tls12, raw.SslProtocol); });
        }

        [Fact]
        public async Task TlsAndPskAuth_SucceedsOnMatch_AndRejectsWrongPsk()
        {
            var opts = new RemoteTlsOptions(UseRsa4096: false, AllowTls12: false, UseEcdsaP384: OperatingSystem.IsWindows() || !MLDsa.IsSupported);
            using var cert = RemoteProto.CreateEphemeralCert(opts);
            var serverPsk = RemoteProto.ResolvePsk("correct-horse-battery", null, null);
            var wrongPsk = RemoteProto.ResolvePsk("wrong-key", null, null);
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = RemoteProto.WrapServerTls(s, cert, opts); RemoteProto.AuthServer(ssl, null, serverPsk); },
                c => { using var ssl = RemoteProto.WrapClientTls(c, "127.0.0.1", opts); RemoteProto.AuthClient(ssl, null, serverPsk); });
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = RemoteProto.WrapServerTls(s, cert, opts); Assert.Throws<AuthenticationException>(() => RemoteProto.AuthServer(ssl, null, serverPsk)); },
                c => { using var ssl = RemoteProto.WrapClientTls(c, "127.0.0.1", opts); Assert.ThrowsAny<Exception>(() => RemoteProto.AuthClient(ssl, null, wrongPsk)); });
        }

        [Fact]
        public async Task TlsSpkiChannelBinding_RejectsMismatchedCertBinding()
        {
            var opts = new RemoteTlsOptions(UseRsa4096: false, AllowTls12: false, UseEcdsaP384: OperatingSystem.IsWindows() || !MLDsa.IsSupported);
            using var serverCert = RemoteProto.CreateEphemeralCert(opts);
            using var mitmCert = RemoteProto.CreateEphemeralCert(opts);
            var serverBinding = RemoteProto.GetCertSpkiHash(serverCert);
            var mitmBinding = RemoteProto.GetCertSpkiHash(mitmCert);
            Assert.NotNull(serverBinding);
            Assert.NotNull(mitmBinding);
            Assert.NotEqual(serverBinding, mitmBinding);
            var psk = RemoteProto.ResolvePsk("binding-test-psk", null, null);
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = RemoteProto.WrapServerTls(s, serverCert, opts); RemoteProto.AuthServer(ssl, null, psk, serverBinding); },
                c => { using var ssl = RemoteProto.WrapClientTls(c, "127.0.0.1", opts); RemoteProto.AuthClient(ssl, null, psk, RemoteProto.GetCertSpkiHash(((SslStream)ssl).RemoteCertificate)); });
            await RemoteProtoTests.RunLoopbackPairAsync(
                s => { using var ssl = RemoteProto.WrapServerTls(s, serverCert, opts); Assert.Throws<AuthenticationException>(() => RemoteProto.AuthServer(ssl, null, psk, serverBinding)); },
                c => { using var ssl = RemoteProto.WrapClientTls(c, "127.0.0.1", opts); Assert.ThrowsAny<Exception>(() => RemoteProto.AuthClient(ssl, null, psk, mitmBinding)); });
        }
    }
}
