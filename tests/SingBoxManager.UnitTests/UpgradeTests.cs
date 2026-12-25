using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SingBoxManager.Domain;
using SingBoxManager.Infrastructure;

namespace SingBoxManager.UnitTests;

public sealed class UpgradeTests
{
    [Fact]
    public void TrustedReleaseRejectsBadChecksumDowngradeAndUnexpectedEntry()
    {
        var folder = Directory.CreateTempSubdirectory("sbm-release-").FullName;
        try
        {
            var path = Path.Combine(folder, "release.zip");
            var binary = new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 1, 2, 3 };
            string Write(bool extra)
            {
                if (File.Exists(path)) File.Delete(path);
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    void Add(string name, byte[] bytes)
                    {
                        using var stream = zip.CreateEntry(name).Open();
                        stream.Write(bytes);
                    }
                    Add("sbm", binary);
                    Add("VERSION", "0.2.1\n"u8.ToArray());
                    Add("SHA256SUMS", Encoding.UTF8.GetBytes(Convert.ToHexStringLower(SHA256.HashData(binary)) + "  sbm\n"));
                    foreach (var name in new[] { "install.sh", "LICENSE.txt", "ThirdPartyNotices.txt" }) Add(name, "fixture"u8.ToArray());
                    if (extra) Add("../escape", "bad"u8.ToArray());
                }
                return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            }
            var checksum = Write(false);
            var result = Upgrader.ReadRelease(path, checksum, new Version(0, 2, 0));
            Assert.Equal(new Version(0, 2, 1), result.Version);
            Assert.Equal(binary, result.Binary);
            Assert.Throws<SbmException>(() => Upgrader.ReadRelease(path, new string('0', 64), new Version(0, 2, 0)));
            Assert.Throws<SbmException>(() => Upgrader.ReadRelease(path, checksum, new Version(0, 2, 1)));
            var malicious = Write(true);
            Assert.Throws<SbmException>(() => Upgrader.ReadRelease(path, malicious, new Version(0, 2, 0)));
        }
        finally { Directory.Delete(folder, true); }
    }
}
