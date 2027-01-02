using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace TicTack.Tests
{
    public class RemoteProtoTests
    {
        [Fact]
        public void DecodeHeader_RejectsInvalidMagicAndOversizedFrame()
        {
            var badMagic = new byte[RemoteProto.HeaderBytes];
            Assert.Throws<InvalidDataException>(() => RemoteProto.DecodeHeader(badMagic));

            var oversized = new byte[RemoteProto.HeaderBytes];
            RemoteProto.EncodeHeader(oversized, (uint)RemoteOp.Ok, RemoteProto.MaxFrameBytes + 1);
            Assert.Throws<InvalidDataException>(() => RemoteProto.DecodeHeader(oversized));
        }

        [Fact]
        public async Task SendGather_MultiSegment_RoundTripsOverTcp()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(() =>
            {
                using var client = listener.AcceptTcpClient();
                using var stream = client.GetStream();
                return RemoteProto.ReadFrame(stream);
            });

            using (var tcp = new TcpClient())
            {
                tcp.Connect(IPAddress.Loopback, port);
                var p1 = Encoding.UTF8.GetBytes("hello-");
                var p2 = Encoding.UTF8.GetBytes("gather-world");
                RemoteProto.SendFrame(tcp.GetStream(), tcp.Client, (uint)RemoteOp.Ok, p1, p2, 0, p2.Length);
            }

            var (op, payload) = await serverTask;
            Assert.Equal((uint)RemoteOp.Ok, op);
            Assert.Equal("hello-gather-world", Encoding.UTF8.GetString(payload));
        }

        [Fact]
        public void TlsOptions_DefaultIsTls13Only_AndTls12NeedsExplicitOverride()
        {
            Assert.Equal(SslProtocols.Tls13, default(RemoteTlsOptions).Protocols);
            Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, new RemoteTlsOptions(false, true).Protocols);
            Assert.Equal(SslProtocols.Tls13, new RemoteTlsOptions(true, false).Protocols);
            Assert.Equal(SslProtocols.Tls13, new RemoteTlsOptions(false, false, true).Protocols);
        }

        [Fact]
        public void DefaultCert_IsMlDsa87_NeverEcOrRsa_AndNeverFallsBack()
        {
            if (!MLDsa.IsSupported)
            {
                Assert.Throws<PlatformNotSupportedException>(() => RemoteProto.CreateEphemeralCert());
                return;
            }
            using var cert = RemoteProto.CreateEphemeralCert();
            Assert.Equal("2.16.840.1.101.3.4.3.19", cert.PublicKey.Oid.Value);
            Assert.Null(cert.GetECDsaPublicKey());
            Assert.Null(cert.GetRSAPublicKey());
        }

        internal static async Task RunLoopbackPairAsync(Action<NetworkStream> server, Action<NetworkStream> client)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var srv = Task.Run(() => { using var c = listener.AcceptTcpClient(); server(c.GetStream()); });
            using (var c = new TcpClient()) { c.Connect(IPAddress.Loopback, port); client(c.GetStream()); }
            await srv;
        }

        [Fact]
        public void RsaOverride_ProducesRsa4096Pss_NoEcKey()
        {
            using var cert = RemoteProto.CreateEphemeralCert(new RemoteTlsOptions(true, false));
            using var rsa = cert.GetRSAPublicKey();
            Assert.NotNull(rsa);
            Assert.Equal(4096, rsa!.KeySize);
            Assert.Null(cert.GetECDsaPublicKey());
        }

        [Fact]
        public void EcdsaP384Override_ProducesP384_NoRsaKey()
        {
            using var cert = RemoteProto.CreateEphemeralCert(new RemoteTlsOptions(false, false, UseEcdsaP384: true));
            using var ecdsa = cert.GetECDsaPublicKey();
            Assert.NotNull(ecdsa);
            Assert.Equal(384, ecdsa!.KeySize);
            Assert.Null(cert.GetRSAPublicKey());
        }

        [Fact]
        public void CreateEphemeralCert_BothOverrides_Throws()
        {
            Assert.Throws<ArgumentException>(() => RemoteProto.CreateEphemeralCert(new RemoteTlsOptions(true, false, true)));
        }
    }
}
