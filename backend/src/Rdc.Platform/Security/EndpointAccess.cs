using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Rdc.Platform.Security;

/// <summary>Admin endpoint: OIDC bearer + MFA + an RDC role granting this permission.</summary>
public sealed record RequirePermissionMetadata(Permission Permission);

/// <summary>Fresh MFA (auth_time within the step-up window) required.</summary>
public sealed record RequireStepUpMetadata;

/// <summary>Agent endpoint: device mTLS (Phase 1). Never reachable with a user token.</summary>
public sealed record AgentEndpointMetadata(bool EnrollmentToken = false);

/// <summary>ERP webhook: HMAC-signed (<see cref="ErpSignature"/>). Never reachable with a user token or device certificate.</summary>
public sealed record ErpEndpointMetadata;

/// <summary>Unauthenticated (health probes only).</summary>
public sealed record PublicEndpointMetadata;

/// <summary>
/// Every endpoint must carry exactly one access class; Rdc.Api refuses to start otherwise (fail closed).
/// </summary>
public static class EndpointAccess
{
    public static TBuilder RequirePermission<TBuilder>(this TBuilder b, Permission p) where TBuilder : IEndpointConventionBuilder =>
        b.WithMetadata(new RequirePermissionMetadata(p));

    public static TBuilder RequireStepUp<TBuilder>(this TBuilder b) where TBuilder : IEndpointConventionBuilder =>
        b.WithMetadata(new RequireStepUpMetadata());

    public static TBuilder AgentEndpoint<TBuilder>(this TBuilder b, bool enrollmentToken = false) where TBuilder : IEndpointConventionBuilder =>
        b.WithMetadata(new AgentEndpointMetadata(enrollmentToken));

    public static TBuilder ErpEndpoint<TBuilder>(this TBuilder b) where TBuilder : IEndpointConventionBuilder =>
        b.WithMetadata(new ErpEndpointMetadata()).AddEndpointFilter(ErpSignature.FilterAsync);

    public static TBuilder PublicEndpoint<TBuilder>(this TBuilder b) where TBuilder : IEndpointConventionBuilder =>
        b.WithMetadata(new PublicEndpointMetadata());
}
