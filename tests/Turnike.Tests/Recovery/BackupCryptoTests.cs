using System.Security.Cryptography;
using Turnike.Edge.Recovery;

namespace Turnike.Tests.Recovery;

public sealed class BackupCryptoTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("turnike-crypto-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(byte[] data)
    {
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(p, data);
        return p;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1 << 20)]
    [InlineData((2 << 20) + 3)]
    public void Round_trip_preserves_every_byte(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        var key = BackupCrypto.NewKey();
        var src = Write(data);
        var enc = src + ".tkb";
        var dec = src + ".out";
        BackupCrypto.Encrypt(src, enc, key);
        Assert.True(BackupCrypto.IsEncrypted(enc));
        BackupCrypto.Decrypt(enc, dec, key);
        Assert.Equal(data, File.ReadAllBytes(dec));
    }

    [Fact]
    public void Tampering_truncation_reordering_and_wrong_key_are_detected()
    {
        var data = RandomNumberGenerator.GetBytes((3 << 20) + 17);
        var key = BackupCrypto.NewKey();
        var src = Write(data);
        var enc = src + ".tkb";
        BackupCrypto.Encrypt(src, enc, key);
        var bytes = File.ReadAllBytes(enc);

        void Fails(byte[] content, byte[]? k = null)
        {
            var p = Write(content);
            var o = p + ".out";
            Assert.ThrowsAny<CryptographicException>(() => BackupCrypto.Decrypt(p, o, k ?? key));
        }

        var flipped = (byte[])bytes.Clone();
        flipped[100] ^= 1;
        Fails(flipped);

        // Son parçayı tamamen kesmek (dosya bir parça sınırında biter): AAD'deki "son parça" bayrağı yakalar.
        var chunk = 12 + 4 + (1 << 20) + 16;
        Fails(bytes[..(24 + (3 * chunk))]);
        Fails(bytes[..^5]);

        // İlk iki parçanın yeri değişirse sıra numarası tutmaz.
        var swapped = (byte[])bytes.Clone();
        Array.Copy(bytes, 24, swapped, 24 + chunk, chunk);
        Array.Copy(bytes, 24 + chunk, swapped, 24, chunk);
        Fails(swapped);

        Fails(bytes, BackupCrypto.NewKey());
    }
}
