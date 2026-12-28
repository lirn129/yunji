using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Yunji.Api.Security;

public sealed class TokenService(YunjiOptions options)
{
    public (string Token, DateTime ExpiresAt) CreateAccessToken(string accountId, string deviceId)
    {
        var expires = DateTime.UtcNow.AddHours(options.AccessTokenHours);
        var key = new SymmetricSecurityKey(Convert.FromBase64String(options.JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: options.JwtIssuer,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, accountId),
                new Claim("dev", deviceId),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            ],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: expires,
            signingCredentials: creds);

        return (new JwtSecurityTokenHandler().WriteToken(token), expires);
    }

    /// <summary>生成 "id.secret" 形式的刷新令牌，服务端只保存 secret 的哈希。</summary>
    public static (string Token, string Id, byte[] Hash) NewRefreshToken()
    {
        var id = Guid.NewGuid().ToString("N");
        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        return ($"{id}.{secret}", id, HashToken(secret));
    }

    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
