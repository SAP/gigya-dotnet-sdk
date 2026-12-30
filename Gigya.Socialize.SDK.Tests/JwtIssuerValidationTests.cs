/*
 * Copyright (C) 2024 SAP SE
 * Tests for issuer ('iss') validation in SigUtils.ValidateSignature(jwt, apiDomain, apiKey)
 */

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gigya.Socialize.SDK.Internals;
using Xunit;

namespace Gigya.Socialize.SDK.Tests;

/// <summary>
/// Verifies that, when an apiKey is supplied, 'iss' is checked if present and ignored if absent.
/// The 'aud' claim is chosen freely by whoever requests the token, so it is never used to reject a token.
/// The public key is seeded into the validator's key cache, so no network access is needed.
/// </summary>
public class JwtIssuerValidationTests
{
    private const string Kid = "test-key-1";
    private const string ApiKey = "4_SiteA_apikey";
    private const string OtherApiKey = "4_SiteB_apikey";

    private sealed class Fixture : IDisposable
    {
        public RSA Rsa { get; } = RSA.Create(2048);
        public string ApiDomain { get; } = $"jwt-iss-test-{Guid.NewGuid():N}.local";

        public Fixture()
        {
            SeedKeyCache(ApiDomain, Rsa.ExportSubjectPublicKeyInfo());
        }

        public string Sign(Dictionary<string, object?> payload)
        {
            var header = JsonSerializer.Serialize(new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = Kid });
            var body = JsonSerializer.Serialize(payload);
            var input = Base64Url(Encoding.UTF8.GetBytes(header)) + "." + Base64Url(Encoding.UTF8.GetBytes(body));
            var signature = Rsa.SignData(Encoding.UTF8.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return input + "." + Base64Url(signature);
        }

        public void Dispose() => Rsa.Dispose();
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static Dictionary<string, object?> Claims(object? iss = null, object? aud = null, long? exp = null)
    {
        var claims = new Dictionary<string, object?>
        {
            ["sub"] = "uid-1",
            ["iat"] = Now - 10,
            ["exp"] = exp ?? Now + 3600
        };
        if (iss != null) claims["iss"] = iss;
        if (aud != null) claims["aud"] = aud;
        return claims;
    }

    private static string IssuerFor(string apiKey, string host = "fidm.gigya.com") => $"https://{host}/jwt/{apiKey}/";

    #region Issuer

    [Fact]
    public void ValidateSignature_IssuerMatchesApiKey_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey)));

        var claims = SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey);

        Assert.NotNull(claims);
        Assert.Equal("uid-1", claims!["sub"]);
    }

    [Theory]
    [InlineData("fidm.us1.gigya.com")]
    [InlineData("fidm.eu1.gigya.com")]
    [InlineData("fidm.example.org")]
    public void ValidateSignature_IssuerHostDiffers_StillReturnsClaims(string host)
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey, host)));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_IssuerForAnotherSite_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(OtherApiKey)));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_IssuerAbsent_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims());

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_NonStringIssuer_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: 12345));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_IssuerNotHttps_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: $"http://fidm.gigya.com/jwt/{ApiKey}/"));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Theory]
    [InlineData("X4_SiteA_apikey")]
    [InlineData("4_SiteA_apikeyX")]
    [InlineData("4_SiteA")]
    public void ValidateSignature_IssuerApiKeyOnlyPartiallyMatches_ReturnsNull(string issuerKey)
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(issuerKey)));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    #endregion

    #region Audience is caller-chosen and never used to reject

    [Fact]
    public void ValidateSignature_AudienceIsCustomString_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey), aud: "my-orders-api"));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_AudienceIsArrayOfCustomValues_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey), aud: new[] { "my-orders-api", "billing-api" }));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    [Fact]
    public void ValidateSignature_AudienceNamesAnotherSite_StillReturnsClaimsWhenIssuerMatches()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey), aud: OtherApiKey));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    #endregion

    #region ApiKey argument

    [Fact]
    public void ValidateSignature_NoApiKey_SkipsIssuerCheck()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(OtherApiKey)));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateSignature_EmptyApiKey_ThrowsArgumentException(string apiKey)
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey)));

        Assert.Throws<ArgumentException>(() => SigUtils.ValidateSignature(token, f.ApiDomain, apiKey));
    }

    [Fact]
    public void ValidateSignature_IssuerMatchesButTokenExpired_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(iss: IssuerFor(ApiKey), exp: Now - 3600));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain, ApiKey));
    }

    #endregion

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void SeedKeyCache(string apiDomain, byte[] publicKey)
    {
        var jwtUtils = typeof(JwtUtils);
        var cache = (System.Collections.IDictionary)jwtUtils.GetField("KeyCache", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var cachedKeyType = jwtUtils.GetNestedType("CachedKey", BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(cachedKeyType)!;
        cachedKeyType.GetProperty("Key")!.SetValue(entry, publicKey);
        cachedKeyType.GetProperty("ExpiresAt")!.SetValue(entry, DateTime.UtcNow.AddHours(1));

        var lockObject = jwtUtils.GetField("CacheLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        lock (lockObject)
        {
            cache[$"{apiDomain}:{Kid}"] = entry;
        }
    }
}
