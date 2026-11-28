using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Infrastructure.CurrentUser
{
    /// <summary>
    /// 基于 JWT ClaimsPrincipal 的当前用户实现。
    /// </summary>
    public class HttpContextCurrentUser : ICurrentUser
    {
        private const int MaxUserNameLength = 128;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly JwtOptions _jwtOptions;

        public HttpContextCurrentUser(
            IHttpContextAccessor httpContextAccessor,
            IOptions<JwtOptions> jwtOptions)
        {
            _httpContextAccessor = httpContextAccessor;
            _jwtOptions = jwtOptions.Value;
        }

        public string UserId =>
            FindClaim(_jwtOptions.UseridClaim, _jwtOptions.FallbackUseridClaims).Value!;

        public string? UserName => ResolveUserName();

        public bool IsAuthenticated =>
            !string.IsNullOrWhiteSpace(UserId);

        private string? ResolveUserName()
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal?.Identity?.IsAuthenticated != true) return null;

            var (matchedClaim, rawName) = FindClaim(
                principal,
                _jwtOptions.UserNameClaim,
                _jwtOptions.FallbackUserNameClaims,
                MaxUserNameLength);

            var familyName = FindClaim(principal, _jwtOptions.FamilyNameClaim, new[] { ClaimTypes.Surname }).Value;
            var givenName = FindClaim(principal, _jwtOptions.GivenNameClaim, new[] { ClaimTypes.GivenName }).Value;
            var composedName = ComposeDisplayName(familyName, givenName);

            if (!string.IsNullOrWhiteSpace(rawName))
            {
                if (_jwtOptions.PreferFamilyNameFirstForChinese
                    && string.Equals(matchedClaim, "name", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(familyName)
                    && !string.IsNullOrWhiteSpace(givenName)
                    && (ContainsChinese(familyName) || ContainsChinese(givenName))
                    && !string.IsNullOrWhiteSpace(composedName)
                    && composedName.Length <= MaxUserNameLength
                    && IsWesternGivenFamilyOrder(rawName, givenName, familyName))
                {
                    return composedName;
                }

                return rawName;
            }

            return !string.IsNullOrWhiteSpace(composedName) && composedName.Length <= MaxUserNameLength
                ? composedName
                : null;
        }

        private string? ComposeDisplayName(string? familyName, string? givenName)
        {
            if (!string.IsNullOrWhiteSpace(familyName) && !string.IsNullOrWhiteSpace(givenName))
            {
                return _jwtOptions.PreferFamilyNameFirstForChinese
                    && (ContainsChinese(familyName) || ContainsChinese(givenName))
                    ? $"{familyName}{givenName}"
                    : $"{givenName} {familyName}";
            }

            return !string.IsNullOrWhiteSpace(familyName) ? familyName : givenName;
        }

        private static bool IsWesternGivenFamilyOrder(string rawName, string givenName, string familyName)
        {
            var normalized = NormalizeSpaces(rawName);
            return string.Equals(normalized, $"{givenName} {familyName}", StringComparison.Ordinal)
                || string.Equals(normalized, $"{givenName}{familyName}", StringComparison.Ordinal);
        }

        private static string NormalizeSpaces(string value) =>
            Regex.Replace(value.Trim(), @"\s+", " ");

        private static bool ContainsChinese(string? value) =>
            !string.IsNullOrEmpty(value) && value.Any(c =>
                (c >= '\u4E00' && c <= '\u9FFF')
                || (c >= '\u3400' && c <= '\u4DBF')
                || (c >= '\uF900' && c <= '\uFAFF'));

        private (string? Claim, string? Value) FindClaim(string primary, IEnumerable<string> fallbacks, int? maxLength = null)
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal?.Identity?.IsAuthenticated != true) return (null, null);
            return FindClaim(principal, primary, fallbacks, maxLength);
        }

        private static (string? Claim, string? Value) FindClaim(
            ClaimsPrincipal principal,
            string primary,
            IEnumerable<string> fallbacks,
            int? maxLength = null)
        {
            foreach (var claim in fallbacks.Prepend(primary))
            {
                if (string.IsNullOrWhiteSpace(claim)) continue;
                var value = principal.FindFirstValue(claim)?.Trim();
                if (!string.IsNullOrWhiteSpace(value) && (!maxLength.HasValue || value.Length <= maxLength.Value))
                    return (claim, value);
            }

            return (null, null);
        }
    }
}
