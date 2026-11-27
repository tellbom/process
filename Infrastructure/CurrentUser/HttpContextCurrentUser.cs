using FlowableWrapper.Domain.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using FlowableWrapper.Configuration;
using System.Security.Claims;

namespace FlowableWrapper.Infrastructure.CurrentUser
{
    /// <summary>
    /// 基于 JWT ClaimsPrincipal 的当前用户实现。
    /// </summary>
    public class HttpContextCurrentUser : ICurrentUser
    {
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
            FindClaim(_jwtOptions.UseridClaim, _jwtOptions.FallbackUseridClaims);

        public string? UserName =>
            FindClaim(_jwtOptions.UserNameClaim, _jwtOptions.FallbackUserNameClaims, 128);

        public bool IsAuthenticated =>
            !string.IsNullOrWhiteSpace(UserId);

        private string? FindClaim(string primary, IEnumerable<string> fallbacks, int? maxLength = null)
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal?.Identity?.IsAuthenticated != true) return null;

            foreach (var claim in fallbacks.Prepend(primary))
            {
                if (string.IsNullOrWhiteSpace(claim)) continue;
                var value = principal.FindFirstValue(claim)?.Trim();
                if (!string.IsNullOrWhiteSpace(value) && (!maxLength.HasValue || value.Length <= maxLength.Value))
                    return value;
            }

            return null;
        }
    }
}
