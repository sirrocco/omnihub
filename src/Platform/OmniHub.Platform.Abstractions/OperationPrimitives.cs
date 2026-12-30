using System.Diagnostics;

namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Distinguishes human operators, AI agents, deterministic automation rules, background workers,
/// and internal system processes in immutable audit, ledger, and outbox trails (ADR-007).
/// </summary>
public enum ActorType
{
    Human,
    Agent,
    Automation,
    Worker,
    System,
}

/// <summary>
/// Canonical uppercase wire/storage tokens for <see cref="ActorType"/>.
/// </summary>
public static class ActorTypes
{
    public const string Human = "HUMAN";
    public const string Agent = "AGENT";
    public const string Automation = "AUTOMATION";
    public const string Worker = "WORKER";
    public const string System = "SYSTEM";

    public static string ToStorageToken(ActorType type) => type switch
    {
        ActorType.Human => Human,
        ActorType.Agent => Agent,
        ActorType.Automation => Automation,
        ActorType.Worker => Worker,
        ActorType.System => System,
        _ => System,
    };

    public static bool TryParse(string? raw, out ActorType type)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            type = ActorType.System;
            return false;
        }

        switch (raw.Trim().ToUpperInvariant())
        {
            case Human:
                type = ActorType.Human;
                return true;
            case Agent:
                type = ActorType.Agent;
                return true;
            case Automation:
                type = ActorType.Automation;
                return true;
            case Worker:
                type = ActorType.Worker;
                return true;
            case System:
                type = ActorType.System;
                return true;
            default:
                type = ActorType.System;
                return false;
        }
    }
}

/// <summary>
/// Dual-identity provenance for any domain mutation: who executed it, which human delegated it
/// (for Agent/Automation principals), and an optional operator-safe reason reference.
/// </summary>
public sealed record ActorIdentity(
    ActorType Type,
    Guid? ActorId = null,
    Guid? OnBehalfOfUserId = null,
    string? ReasonRef = null)
{
    public static readonly ActorIdentity System = new(ActorType.System);
    public static readonly ActorIdentity Worker = new(ActorType.Worker);

    public string TypeToken => ActorTypes.ToStorageToken(Type);
}

/// <summary>
/// Ambient execution provenance and causal lineage injected into modules (ADR-007).
/// Eliminates pass-through actor/correlation variables across domain command signatures (APOSD Ch. 7–8).
/// </summary>
public interface IOperationContext
{
    ActorIdentity Actor { get; }
    string CorrelationId { get; }
    string? CausationId { get; }
}

/// <summary>
/// Normalized, storage-ready provenance snapshot derived once from <see cref="IOperationContext"/>
/// so modules never duplicate Guid.Empty or sanitization logic (APOSD Ch. 5 &amp; 8).
/// </summary>
public sealed record OperationProvenance(
    string ActorType,
    Guid? ActorId,
    Guid? OnBehalfOfUserId,
    string? CorrelationId,
    string? CausationId,
    string? ReasonRef);

public static class OperationContextExtensions
{
    private const string ZeroTraceId = "00000000000000000000000000000000";

    public static string? ResolveActiveTraceId()
    {
        var traceId = Activity.Current?.TraceId.ToString();
        return !string.IsNullOrWhiteSpace(traceId) && !string.Equals(traceId, ZeroTraceId, StringComparison.Ordinal)
            ? traceId
            : null;
    }

    public static OperationProvenance CaptureProvenance(
        this IOperationContext context,
        ActorType fallbackWhenSystem = ActorType.System,
        Guid? explicitActorId = null,
        string? explicitReason = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var actor = context.Actor;
        var contextActorId = actor.ActorId is { } ctxId && ctxId != Guid.Empty ? ctxId : (Guid?)null;
        var validExplicitActorId = explicitActorId is { } expId && expId != Guid.Empty ? expId : (Guid?)null;
        var effectiveActorId = contextActorId ?? validExplicitActorId;

        var effectiveType = actor.Type == ActorType.System
            ? (effectiveActorId.HasValue && fallbackWhenSystem == ActorType.System ? ActorType.Human : fallbackWhenSystem)
            : actor.Type;

        var obo = actor.OnBehalfOfUserId is { } oboId && oboId != Guid.Empty ? oboId : (Guid?)null;
        var correlationId = DiagnosticSanitizer.SanitizeCorrelationId(context.CorrelationId);
        var causationId = DiagnosticSanitizer.SanitizeCorrelationId(context.CausationId);

        var rawReason = string.IsNullOrWhiteSpace(explicitReason) ? actor.ReasonRef : explicitReason;
        var sanitizedReason = DiagnosticSanitizer.SanitizeDiagnosticText(rawReason, maxLength: 256);

        return new OperationProvenance(
            ActorTypes.ToStorageToken(effectiveType),
            effectiveActorId,
            obo,
            correlationId,
            causationId,
            string.IsNullOrEmpty(sanitizedReason) ? null : sanitizedReason);
    }
}

/// <summary>
/// Default fallback context used outside HTTP scopes (background jobs, direct contract tests).
/// </summary>
public sealed class DefaultOperationContext : IOperationContext
{
    private readonly string _fallbackCorrelationId = Guid.CreateVersion7().ToString("N");

    public ActorIdentity Actor => ActorIdentity.System;

    public string CorrelationId =>
        OperationContextExtensions.ResolveActiveTraceId() ?? _fallbackCorrelationId;

    public string? CausationId => null;
}

/// <summary>
/// Declarative risk classification enforced fail-closed on every <c>/api/*</c> route (ADR-007).
/// Enables future MCP/Agent policy gateways to auto-derive autonomy levels and approval gates.
/// </summary>
public enum OperationRiskTier
{
    /// <summary>Pure read-only query with zero state mutation or external side effects.</summary>
    ReadOnly,

    /// <summary>Tenant-scoped internal state mutation with no external billing or third-party writes.</summary>
    ReversibleWrite,

    /// <summary>Triggers outbound third-party marketplace/carrier API writes or physical fulfillment side effects.</summary>
    ExternalSideEffect,

    /// <summary>Direct fiscal/invoicing, tenant execution-mode, or privileged RBAC/identity impact.</summary>
    FinancialOrSecurityImpact,
}

/// <summary>
/// Declares whether a caller or AI agent can safely retry an operation, and whether an explicit
/// caller-supplied idempotency key is required (ADR-007).
/// </summary>
public enum OperationIdempotencyMode
{
    /// <summary>Safe to retry without an explicit idempotency key (reads, upserts, state-convergent transitions).</summary>
    NaturallyIdempotent,

    /// <summary>Safe to retry when the caller supplies the same explicit <c>idempotencyKey</c>.</summary>
    KeyedIdempotent,

    /// <summary>Not guaranteed idempotent on blind retry; callers should inspect state before retrying.</summary>
    NonIdempotent,
}

/// <summary>
/// Endpoint metadata declaring an operation's risk tier and idempotency semantics (ADR-007).
/// Omitting this metadata on a <c>/api/*</c> route fails closed with 403 Forbidden.
/// </summary>
public sealed record OperationRiskMetadata(
    OperationRiskTier Tier,
    OperationIdempotencyMode IdempotencyMode = OperationIdempotencyMode.NonIdempotent)
{
    public bool IsIdempotent => IdempotencyMode != OperationIdempotencyMode.NonIdempotent;

    public static readonly OperationRiskMetadata ReadOnly =
        new(OperationRiskTier.ReadOnly, OperationIdempotencyMode.NaturallyIdempotent);

    public static readonly OperationRiskMetadata ReversibleWrite =
        new(OperationRiskTier.ReversibleWrite, OperationIdempotencyMode.NonIdempotent);

    public static readonly OperationRiskMetadata NaturallyIdempotentReversibleWrite =
        new(OperationRiskTier.ReversibleWrite, OperationIdempotencyMode.NaturallyIdempotent);

    public static readonly OperationRiskMetadata KeyedIdempotentReversibleWrite =
        new(OperationRiskTier.ReversibleWrite, OperationIdempotencyMode.KeyedIdempotent);

    public static readonly OperationRiskMetadata ExternalSideEffect =
        new(OperationRiskTier.ExternalSideEffect, OperationIdempotencyMode.NonIdempotent);

    public static readonly OperationRiskMetadata NaturallyIdempotentExternalSideEffect =
        new(OperationRiskTier.ExternalSideEffect, OperationIdempotencyMode.NaturallyIdempotent);

    public static readonly OperationRiskMetadata KeyedIdempotentExternalSideEffect =
        new(OperationRiskTier.ExternalSideEffect, OperationIdempotencyMode.KeyedIdempotent);

    public static readonly OperationRiskMetadata FinancialOrSecurityImpact =
        new(OperationRiskTier.FinancialOrSecurityImpact, OperationIdempotencyMode.NonIdempotent);

    public static readonly OperationRiskMetadata NaturallyIdempotentFinancialOrSecurityImpact =
        new(OperationRiskTier.FinancialOrSecurityImpact, OperationIdempotencyMode.NaturallyIdempotent);

    public static readonly OperationRiskMetadata KeyedIdempotentFinancialOrSecurityImpact =
        new(OperationRiskTier.FinancialOrSecurityImpact, OperationIdempotencyMode.KeyedIdempotent);
}

/// <summary>
/// Deterministic, machine-actionable next-step hint attached to operational DTOs (ADR-007).
/// Gives both the Angular UI and future AI agents one authoritative state-machine contract.
/// </summary>
public sealed record OperationalAffordance(
    string Action,
    string Description,
    bool Blocked = false,
    string? BlockedReason = null);

/// <summary>
/// Stable machine-readable error codes emitted in RFC 9457 ProblemDetails extensions (ADR-007).
/// </summary>
public static class OmniHubErrorCodes
{
    public const string AuthRequired = "AUTH_REQUIRED";
    public const string Forbidden = "FORBIDDEN";
    public const string PasswordChangeRequired = "PASSWORD_CHANGE_REQUIRED";
    public const string UnclassifiedEndpoint = "UNCLASSIFIED_ENDPOINT";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Conflict = "CONFLICT";
    public const string NotFound = "NOT_FOUND";
    public const string InternalError = "INTERNAL_ERROR";
}

/// <summary>
/// Pre-sanitized, machine-actionable domain exception safe to surface in HTTP ProblemDetails
/// without exposing internal SQL constraints, credentials, or stack traces (ADR-007).
/// </summary>
public sealed class DomainOperationException(
    string errorCode,
    string safeMessage,
    int suggestedHttpStatus = 409,
    bool retryable = false,
    string? suggestedAction = null,
    Exception? inner = null)
    : Exception(DiagnosticSanitizer.SanitizeDiagnosticText(safeMessage, maxLength: 300), inner)
{
    public string ErrorCode { get; } = string.IsNullOrWhiteSpace(errorCode) ? OmniHubErrorCodes.Conflict : errorCode.Trim();
    public int SuggestedHttpStatus { get; } = suggestedHttpStatus is >= 400 and <= 599 ? suggestedHttpStatus : 409;
    public bool Retryable { get; } = retryable;
    public string? SuggestedAction { get; } = string.IsNullOrWhiteSpace(suggestedAction) ? null : suggestedAction.Trim();
}
