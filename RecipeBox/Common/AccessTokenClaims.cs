using System.Globalization;
using System.Security.Claims;

namespace RecipeBox.Common
{
    internal static class AccessTokenClaims
    {
        public const string SessionId = "SessionId";

        public static int? ReadPositiveInt(ClaimsPrincipal? principal, string type)
        {
            return int.TryParse(principal?.FindFirst(type)?.Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;
        }

        public static Guid? ReadSessionId(ClaimsPrincipal? principal)
        {
            return Guid.TryParseExact(principal?.FindFirst(SessionId)?.Value, "D", out var id) &&
                id != Guid.Empty ? id : null;
        }
    }
}
