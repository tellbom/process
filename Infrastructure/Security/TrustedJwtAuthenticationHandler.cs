using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FlowableWrapper.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Infrastructure.Security
{
    public sealed class TrustedJwtAuthenticationHandler
        : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private readonly JwtOptions _jwtOptions;

        public TrustedJwtAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            ISystemClock clock,
            IOptions<JwtOptions> jwtOptions)
            : base(options, logger, encoder, clock)
        {
            _jwtOptions = jwtOptions.Value;
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.FirstOrDefault();
            const string prefix = "Bearer ";

            if (string.IsNullOrWhiteSpace(header)
                || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateFromHeaderOrNoResult());
            }

            var token = header[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(token))
            {
                return Task.FromResult(AuthenticateFromHeaderOrNoResult());
            }

            try
            {
                var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
                var identity = new ClaimsIdentity(jwt.Claims, Scheme.Name);
                var principal = new ClaimsPrincipal(identity);
                var ticket = new AuthenticationTicket(principal, Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
            catch (Exception ex)
            {
                return Task.FromResult(AuthenticateResult.Fail(ex));
            }
        }

        private AuthenticateResult AuthenticateFromHeaderOrNoResult()
        {
            if (!_jwtOptions.AllowHeaderIdentity)
                return AuthenticateResult.NoResult();

            var userId = Request.Headers["X-User-Id"].FirstOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(userId))
                return AuthenticateResult.NoResult();

            var claims = new List<Claim>
            {
                new(_jwtOptions.UseridClaim, userId)
            };

            var rawName = Request.Headers["X-User-Name"].FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(rawName))
            {
                var userName = DecodeHeaderName(rawName);
                if (!string.IsNullOrWhiteSpace(userName))
                    claims.Add(new Claim(_jwtOptions.UserNameClaim, userName));
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }

        private static string DecodeHeaderName(string rawName)
        {
            try
            {
                return rawName.Contains('%') ? Uri.UnescapeDataString(rawName) : rawName;
            }
            catch
            {
                return rawName;
            }
        }
    }
}
