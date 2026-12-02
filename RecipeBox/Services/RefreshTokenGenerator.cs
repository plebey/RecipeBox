using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace RecipeBox.Services
{
    internal static class RefreshTokenGenerator
    {
        private const int RandomByteCount = 32;

        public static (string Token, byte[] Hash) Generate()
        {
            var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomByteCount));
            return (token, Hash(token));
        }

        public static bool IsValidFormat(string token)
        {
            return token.Length == Base64Url.GetEncodedLength(RandomByteCount) && Base64Url.IsValid(token);
        }

        public static byte[] Hash(string token)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(token));
        }
    }
}
