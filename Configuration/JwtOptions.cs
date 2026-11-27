namespace FlowableWrapper.Configuration
{
    public sealed class JwtOptions
    {
        public const string SectionName = "Jwt";

        public string Mode { get; set; } = "Oidc";

        public string Authority { get; set; } = string.Empty;

        public bool RequireHttpsMetadata { get; set; } = true;

        public string UseridClaim { get; set; } = "userid";

        public IList<string> FallbackUseridClaims { get; set; } =
            new List<string> { "sub", "employee_id", "uid" };

        public string UserNameClaim { get; set; } = "name";

        public IList<string> FallbackUserNameClaims { get; set; } = new List<string>();

        /// <summary>内网模式：允许服务端代理指定 employeeId / operatorId 并对缺少的 requestId / userName 做宽容兜底。</summary>
        public bool AllowDelegatedOperator { get; set; } = false;

        /// <summary>内网模式：允许在未携带 Bearer Token 时通过 X-User-Id / X-User-Name 请求头识别操作人。</summary>
        public bool AllowHeaderIdentity { get; set; } = false;
    }
}
