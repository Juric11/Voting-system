using System.Security.Cryptography;
using System.Text;

namespace StiElection;

internal static class VotingCodeProtection
{
    private static readonly Lazy<byte[]> Key = new(LoadKey);
    private static readonly Lazy<byte[]> LookupKey = new(() => HMACSHA256.HashData(Key.Value,"voting-code-lookup"u8));
    private static readonly Lazy<byte[]> EncryptionKey = new(() => HMACSHA256.HashData(Key.Value,"voting-code-encryption"u8));

    public static byte[] Lookup(Guid electionId, string code) =>
        HMACSHA256.HashData(LookupKey.Value, Encoding.ASCII.GetBytes($"{electionId:D}:{code}"));

    public static byte[] Protect(Guid electionId, string code)
    {
        var data = new byte[34];
        RandomNumberGenerator.Fill(data.AsSpan(0,12));
        using var cipher = new AesGcm(EncryptionKey.Value,16);
        cipher.Encrypt(data.AsSpan(0,12),Encoding.ASCII.GetBytes(code),data.AsSpan(28,6),
            data.AsSpan(12,16),electionId.ToByteArray());
        return data;
    }

    public static string Read(Guid electionId, byte[] data)
    {
        Span<byte> code = stackalloc byte[6];
        using var cipher = new AesGcm(EncryptionKey.Value,16);
        cipher.Decrypt(data.AsSpan(0,12),data.AsSpan(28,6),data.AsSpan(12,16),code,electionId.ToByteArray());
        return Encoding.ASCII.GetString(code);
    }

    private static byte[] LoadKey()
    {
        var configured = Environment.GetEnvironmentVariable("STIELECTION_VOTING_CODE_KEY");
        if (!string.IsNullOrWhiteSpace(configured)) return CheckKey(Convert.FromBase64String(configured));

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"StiElection");
        var path = Path.Combine(folder,"voting-code.key");
        if (File.Exists(path)) return CheckKey(File.ReadAllBytes(path));

        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("Set STIELECTION_VOTING_CODE_KEY to a base64-encoded, randomly generated 32-byte secret.");
        Directory.CreateDirectory(folder);
        var key = RandomNumberGenerator.GetBytes(32);
        var temporary = Path.Combine(folder,$"voting-code-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(temporary,key);
        try { File.Move(temporary,path); }
        catch (IOException) when (File.Exists(path)) { return CheckKey(File.ReadAllBytes(path)); }
        finally { File.Delete(temporary); }
        return key;
    }

    private static byte[] CheckKey(byte[] key) =>
        key.Length == 32 ? key : throw new InvalidOperationException("The voting code protection key must contain 32 bytes.");
}
