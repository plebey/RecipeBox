using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace RecipeBox.Services
{
    internal static class RefreshTokenGenerator
    {
        public static (string Token, byte[] Hash) Generate()
        {
            var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            return (token, Hash(token));
        }

        public static byte[] Hash(string token)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(token));
        }
    }
}
