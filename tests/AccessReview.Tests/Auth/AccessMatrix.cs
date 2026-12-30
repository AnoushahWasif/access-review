using AccessReview.Web.Auth;

namespace AccessReview.Tests.Auth;

/// <summary>
/// Who may call what (TESTING.md, "The access matrix"). One line per endpoint: its declared
/// access, then the status each caller gets for a request with an empty JSON body. A disabled
/// user's session must always get the anonymous answer, so it has no column of its own.
/// Adding an endpoint without a line here fails <see cref="EndpointInventoryTests"/>.
/// </summary>
internal static class AccessMatrix
{
    private const string Anonymous = EndpointInventoryTests.Anonymous;

    public static readonly IReadOnlyList<Row> Rows =
    [
        //   endpoint                                access                     anon member auditor admin
        new("GET /api/v1/auth/csrf",                 Anonymous,                 200, 200, 200, 200),
        new("POST /api/v1/auth/login",               Anonymous,                 400, 400, 400, 400),
        new("POST /api/v1/auth/totp",                Anonymous,                 400, 400, 400, 400),
        new("GET /api/v1/auth/methods",              Anonymous,                 200, 200, 200, 200),
        new("POST /api/v1/auth/sso/start",           Anonymous,                 404, 404, 404, 404),
        new("POST /api/v1/auth/sso/link",            Policies.SignedIn,         401, 404, 404, 404),
        new("GET /{*path:spa}",                      Anonymous,                 200, 200, 200, 200, Url: "/reviews"),
        new("GET /api/v1/auth/me",                   Policies.SignedIn,         401, 200, 200, 200),
        new("GET /api/v1/auth/recovery-codes",       Policies.SignedIn,         401, 200, 200, 200),
        new("POST /api/v1/auth/recovery-codes",      Policies.SignedIn,         401, 400, 400, 400),
        new("POST /api/v1/invitations",              Policies.Admin,            401, 403, 403, 400),
        new("POST /api/v1/invitations/preview",      Anonymous,                 404, 404, 404, 404),
        new("POST /api/v1/invitations/accept",       Anonymous,                 404, 404, 404, 404),
        new("POST /api/v1/invitations/sso",          Anonymous,                 404, 404, 404, 404),
        new("GET /api/v1/invitations",               Policies.Admin,            401, 403, 403, 200),
        new("POST /api/v1/invitations/{id:guid}/revoke", Policies.Admin,        401, 403, 403, 404, Url: $"/api/v1/invitations/{Guid.Empty}/revoke"),
        new("GET /api/v1/users",                     Policies.Admin,            401, 403, 403, 200),
        new("PATCH /api/v1/users/{id:guid}",         Policies.Admin,            401, 403, 403, 400, Url: $"/api/v1/users/{Guid.Empty}"),
        new("POST /api/v1/users/{id:guid}/totp-reset", Policies.Admin,          401, 403, 403, 404, Url: $"/api/v1/users/{Guid.Empty}/totp-reset"),
        new("PUT /api/v1/users/{id:guid}/person",    Policies.Admin,            401, 403, 403, 400, Url: $"/api/v1/users/{Guid.Empty}/person"),
        new("POST /api/v1/users/{id:guid}/sso-unlink", Policies.Admin,          401, 403, 403, 404, Url: $"/api/v1/users/{Guid.Empty}/sso-unlink"),
        new("GET /api/v1/audit-events",              Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("GET /api/v1/audit-events/verify",       Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("POST /api/v1/people/import",            Policies.Admin,            401, 403, 403, 400),
        new("GET /api/v1/people",                    Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("GET /api/v1/jobs/{id:guid}",            Policies.Admin,            401, 403, 403, 404, Url: $"/api/v1/jobs/{Guid.Empty}"),
        new("POST /api/v1/systems",                  Policies.Admin,            401, 403, 403, 400),
        new("GET /api/v1/systems",                   Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("PATCH /api/v1/systems/{id:guid}",       Policies.Admin,            401, 403, 403, 400, Url: $"/api/v1/systems/{Guid.Empty}"),
        new("POST /api/v1/systems/{id:guid}/import", Policies.Admin,            401, 403, 403, 404, Url: $"/api/v1/systems/{Guid.Empty}/import"),
        new("GET /api/v1/accounts",                  Policies.Admin,            401, 403, 403, 200),
        new("PUT /api/v1/accounts/{id:guid}/person", Policies.Admin,            401, 403, 403, 404, Url: $"/api/v1/accounts/{Guid.Empty}/person"),
        new("POST /api/v1/systems/{id:guid}/sync",   Policies.Admin,            401, 403, 403, 404, Url: $"/api/v1/systems/{Guid.Empty}/sync"),
        new("GET /api/v1/systems/{id:guid}/sync-runs", Policies.AdminOrAuditor, 401, 403, 404, 404, Url: $"/api/v1/systems/{Guid.Empty}/sync-runs"),
        new("POST /api/v1/campaigns",                Policies.Admin,            401, 403, 403, 400),
        new("GET /api/v1/campaigns",                 Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("GET /api/v1/campaigns/{id:guid}",       Policies.AdminOrAuditor,   401, 403, 404, 404, Url: $"/api/v1/campaigns/{Guid.Empty}"),
        new("GET /api/v1/campaigns/{id:guid}/items", Policies.AdminOrAuditor,   401, 403, 404, 404, Url: $"/api/v1/campaigns/{Guid.Empty}/items"),
        new("POST /api/v1/campaigns/{id:guid}/activate", Policies.Admin,        401, 403, 403, 404, Url: $"/api/v1/campaigns/{Guid.Empty}/activate"),
        new("POST /api/v1/campaigns/{id:guid}/close", Policies.Admin,           401, 403, 403, 404, Url: $"/api/v1/campaigns/{Guid.Empty}/close"),
        new("PUT /api/v1/campaigns/{id:guid}/items/{itemId:guid}/reviewer", Policies.Admin, 401, 403, 403, 400, Url: $"/api/v1/campaigns/{Guid.Empty}/items/{Guid.Empty}/reviewer"),
        new("POST /api/v1/campaigns/{id:guid}/reassign", Policies.Admin,        401, 403, 403, 400, Url: $"/api/v1/campaigns/{Guid.Empty}/reassign"),
        new("GET /api/v1/reviews/items",           Policies.SignedIn,         401, 200, 200, 200),
        new("PUT /api/v1/reviews/items/{id:guid}/decision", Policies.Reviewer,  401, 400, 403, 400, Url: $"/api/v1/reviews/items/{Guid.Empty}/decision"),
        new("POST /api/v1/reviews/items/bulk-keep", Policies.Reviewer,         401, 400, 403, 400),
        new("GET /api/v1/campaigns/{id:guid}/evidence", Policies.AdminOrAuditor, 401, 403, 404, 404, Url: $"/api/v1/campaigns/{Guid.Empty}/evidence"),
        new("GET /api/v1/approvals",                 Policies.AdminOrAuditor,   401, 403, 200, 200),
        new("POST /api/v1/approvals/{id:guid}/approve", Policies.Admin,         401, 403, 403, 404, Url: $"/api/v1/approvals/{Guid.Empty}/approve"),
        new("POST /api/v1/approvals/{id:guid}/reject", Policies.Admin,          401, 403, 403, 404, Url: $"/api/v1/approvals/{Guid.Empty}/reject"),
        new("GET /api/v1/remediations",             Policies.SignedIn,         401, 200, 200, 200),
        new("POST /api/v1/remediations/{id:guid}/done", Policies.SignedIn,      401, 404, 404, 404, Url: $"/api/v1/remediations/{Guid.Empty}/done"),
        new("PUT /api/v1/remediations/{id:guid}/owner", Policies.Admin,         401, 403, 403, 400, Url: $"/api/v1/remediations/{Guid.Empty}/owner"),
        new("ANY /health/live",                      Anonymous,                 200, 200, 200, 200),
        // Last: it ends the caller's session.
        new("POST /api/v1/auth/logout",              Policies.SignedIn,         401, 204, 204, 204),
    ];

    /// <param name="Url">What to request when the route has parameters.</param>
    internal sealed record Row(
        string Endpoint, string Access, int Anonymous, int Member, int Auditor, int Admin, string? Url = null)
    {
        public HttpMethod Method => Endpoint.Split(' ')[0] is "ANY" ? HttpMethod.Get : new HttpMethod(Endpoint.Split(' ')[0]);

        public string Path => Url ?? Endpoint.Split(' ')[1];
    }
}
