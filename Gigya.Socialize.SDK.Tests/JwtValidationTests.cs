/*
 * Copyright (C) 2024 SAP SE
 * Tests for JWT validation (JwtUtils / SigUtils.ValidateSignature)
 */

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gigya.Socialize.SDK.Internals;
using Xunit;

namespace Gigya.Socialize.SDK.Tests;

/// <summary>
/// Verifies that JWT validation enforces signature, 'iat' and 'exp'.
/// The public key is seeded into the validator's key cache, so no network access is needed.
/// </summary>
public class JwtValidationTests
{
    private const string Kid = "test-key-1";
    private const long LeewaySeconds = 30;

    private sealed class Fixture : IDisposable
    {
        public RSA Rsa { get; } = RSA.Create(2048);
        public string ApiDomain { get; } = $"jwt-test-{Guid.NewGuid():N}.local";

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

    private static Dictionary<string, object?> Claims(long? iat, object? exp)
    {
        var claims = new Dictionary<string, object?> { ["sub"] = "uid-1" };
        if (iat.HasValue) claims["iat"] = iat.Value;
        if (exp != null) claims["exp"] = exp;
        return claims;
    }

    [Fact]
    public void ValidateSignature_ValidUnexpiredToken_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 10, Now + 3600));

        var claims = SigUtils.ValidateSignature(token, f.ApiDomain);

        Assert.NotNull(claims);
        Assert.Equal("uid-1", claims!["sub"]);
    }

    [Fact]
    public void ValidateSignature_ExpiredToken_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 7200, Now - 3600));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_ExpiredBeyondLeeway_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 1000, Now - LeewaySeconds - 10));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_ExpiredWithinLeeway_ReturnsClaims()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 1000, Now - LeewaySeconds / 2));

        Assert.NotNull(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_MissingExp_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 86400, null));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_NonNumericExp_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now - 10, "never"));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_FutureIat_ReturnsNull()
    {
        using var f = new Fixture();
        var token = f.Sign(Claims(Now + 9999, Now + 99999));

        Assert.Null(SigUtils.ValidateSignature(token, f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_TamperedPayload_ReturnsNull()
    {
        using var f = new Fixture();
        var parts = f.Sign(Claims(Now - 10, Now + 3600)).Split('.');
        var forged = Claims(Now - 10, Now + 3600);
        forged["sub"] = "someone-else";
        parts[1] = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(forged)));

        Assert.Null(SigUtils.ValidateSignature(string.Join('.', parts), f.ApiDomain));
    }

    [Fact]
    public void ValidateSignature_SignedByDifferentKey_ReturnsNull()
    {
        using var f = new Fixture();
        using var other = RSA.Create(2048);
        var header = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = Kid })));
        var body = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Claims(Now - 10, Now + 3600))));
        var signature = other.SignData(Encoding.UTF8.GetBytes(header + "." + body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        Assert.Null(SigUtils.ValidateSignature(header + "." + body + "." + Base64Url(signature), f.ApiDomain));
    }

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
