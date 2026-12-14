using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Turnike.Edge.Recovery;

/// <summary>
/// Yedek dosyası şifreleme (Master 12.5 "Yedek ve dışa aktarım: şifreleme", 15.3 adım 2). AES-256-GCM, 1 MiB
/// parçalar. Biçim: "TKB1" | 16 bayt dosya kimliği | parça boyu (4) | parçalar. Her parça: nonce (12) | açık uzunluk (4)
/// | şifreli | etiket (16). Ek doğrulanan veri: dosya kimliği | parça sırası (8) | son parça (1). Böylece parça
/// sırası değişirse, parça çıkarılırsa veya dosya kesilirse çözme başarısız olur.
/// </summary>
public static class BackupCrypto
{
    private static readonly byte[] Magic = "TKB1"u8.ToArray();
    private const int ChunkSize = 1 << 20;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    public static byte[] LoadKey(string path)
    {
        var text = File.ReadAllText(path).Trim();
        var key = Convert.FromBase64String(text);
        if (key.Length != 32)
        {
            throw new CryptographicException("Yedek anahtarı 32 bayt (base64) olmalı.");
        }

        return key;
    }

    public static bool IsEncrypted(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> head = stackalloc byte[4];
        return fs.Read(head) == 4 && head.SequenceEqual(Magic);
    }

    public static void Encrypt(string sourcePath, string destinationPath, byte[] key)
    {
        using var aes = new AesGcm(key, TagSize);
        using var input = File.OpenRead(sourcePath);
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write);
        var fileId = RandomNumberGenerator.GetBytes(16);
        output.Write(Magic);
        output.Write(fileId);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, ChunkSize);
        output.Write(size);

        var plain = new byte[ChunkSize];
        var next = new byte[ChunkSize];
        var cipher = new byte[ChunkSize];
        var read = ReadFull(input, plain);
        long index = 0;
        var len = new byte[4];
        while (true)
        {
            var nextRead = read == ChunkSize ? ReadFull(input, next) : 0;
            var last = nextRead == 0;
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            aes.Encrypt(nonce, plain.AsSpan(0, read), cipher.AsSpan(0, read), tag, Aad(fileId, index, last));
            output.Write(nonce);
            BinaryPrimitives.WriteInt32BigEndian(len, read);
            output.Write(len);
            output.Write(cipher, 0, read);
            output.Write(tag);
            if (last)
            {
                break;
            }

            (plain, next) = (next, plain);
            read = nextRead;
            index++;
        }

        output.Flush(true);
    }

    public static void Decrypt(string sourcePath, string destinationPath, byte[] key)
    {
        using var aes = new AesGcm(key, TagSize);
        using var input = File.OpenRead(sourcePath);
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write);
        var header = new byte[24];
        if (ReadFull(input, header) != 24 || !header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new CryptographicException("Şifreli yedek biçimi tanınmadı.");
        }

        var fileId = header[4..20];
        var chunk = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4));
        if (chunk is <= 0 or > 64 << 20)
        {
            throw new CryptographicException("Geçersiz parça boyu.");
        }

        var nonce = new byte[NonceSize];
        var lenBuf = new byte[4];
        var tag = new byte[TagSize];
        var cipher = new byte[chunk];
        var plain = new byte[chunk];
        long index = 0;
        while (true)
        {
            if (ReadFull(input, nonce) != NonceSize || ReadFull(input, lenBuf) != 4)
            {
                throw new CryptographicException("Yedek kesik: son parça bulunamadı.");
            }

            var len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
            if (len < 0 || len > chunk || ReadFull(input, cipher.AsSpan(0, len)) != len || ReadFull(input, tag) != TagSize)
            {
                throw new CryptographicException("Yedek kesik veya bozuk.");
            }

            // Son parça olup olmadığı dosyanın bitip bitmediğinden anlaşılır; AAD bunu doğrular.
            var last = input.Position == input.Length;
            aes.Decrypt(nonce, cipher.AsSpan(0, len), tag, plain.AsSpan(0, len), Aad(fileId, index, last));
            output.Write(plain, 0, len);
            if (last)
            {
                break;
            }

            index++;
        }

        output.Flush(true);
    }

    private static byte[] Aad(byte[] fileId, long index, bool last)
    {
        var aad = new byte[16 + 8 + 1];
        fileId.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(16), index);
        aad[24] = last ? (byte)1 : (byte)0;
        return aad;
    }

    private static int ReadFull(Stream s, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = s.Read(buffer[total..]);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }
}
