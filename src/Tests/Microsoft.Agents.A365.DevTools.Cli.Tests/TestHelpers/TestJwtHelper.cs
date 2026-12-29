// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;

namespace Microsoft.Agents.A365.DevTools.Cli.Tests.TestHelpers;

/// <summary>
/// Builds unsigned compact JWT strings (header.payload.sig) for unit tests that exercise
/// JWT claim decoding and validation without acquiring real Entra tokens.
/// </summary>
internal static class TestJwtHelper
{
    internal static string CreateJwt(
        string? tid = null,
        string? aud = null,
        long? exp = null,
        string? upn = null,
        string? scp = null)
    {
        var claims = new Dictionary<string, object?>();
        if (tid is not null) claims["tid"] = tid;
        if (aud is not null) claims["aud"] = aud;
        if (exp.HasValue) claims["exp"] = exp.Value;
        if (upn is not null) claims["upn"] = upn;
        if (scp is not null) claims["scp"] = scp;

        return CreateJwtFromClaims(claims);
    }

    internal static string CreateValidGraphJwt(
        string tenantId,
        string audience = "https://graph.microsoft.com",
        string? upn = "admin@contoso.com")
        => CreateJwt(
            tid: tenantId,
            aud: audience,
            exp: DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            upn: upn);

    internal static string CreateJwtFromClaims(IDictionary<string, object?> claims)
    {
        var headerJson = JsonSerializer.Serialize(new { alg = "RS256", typ = "JWT" });
        var payloadJson = JsonSerializer.Serialize(claims);
        return $"{Base64UrlEncode(headerJson)}.{Base64UrlEncode(payloadJson)}.test-signature";
    }

    private static string Base64UrlEncode(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
