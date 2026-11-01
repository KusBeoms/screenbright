using System.Security.Cryptography;
using ScreenBright.Core.Update;

namespace ScreenBright.Tests;

public class UpdaterTests
{
    [Fact]
    public void Signature_must_match_both_key_and_data()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportSubjectPublicKeyInfoPem();
        var data = "ScreenBright.exe"u8.ToArray();
        var signature = Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256));

        Assert.True(Updater.VerifySignature(data, signature, pem));
        Assert.True(Updater.VerifySignature(data, signature + "\n", pem));
        Assert.False(Updater.VerifySignature("tampered"u8.ToArray(), signature, pem));

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(Updater.VerifySignature(data, signature, other.ExportSubjectPublicKeyInfoPem()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    public void Garbage_signature_is_rejected_not_thrown(string signature)
    {
        Assert.False(Updater.VerifySignature([1, 2, 3], signature));
    }

    [Fact]
    public async Task Repository_must_look_like_owner_slash_name()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.DownloadLatestAsync("not a repo"));
    }
}
