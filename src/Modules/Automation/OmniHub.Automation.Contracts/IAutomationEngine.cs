using OmniHub.Platform.Abstractions;

namespace OmniHub.Automation.Contracts;

public sealed record CustomOrderStatusDto(string StatusCode, string DisplayName, string ColorHex, int SortOrder);

public sealed record UpsertCustomStatusCommand(
    TenantId TenantId,
    string StatusCode,
    string DisplayName,
    string ColorHex,
    int SortOrder);

public sealed record CreateAutomationRuleCommand(
    TenantId TenantId,
    string Name,
    string TriggerEvent,
    string ActionType,
    string ActionTarget,
    string? ConditionChannelId = null);

public sealed record AutomationRuleDto(
    Guid RuleId,
    string Name,
    string TriggerEvent,
    string? ConditionChannelId,
    string ActionType,
    string ActionTarget,
    bool Enabled);

public sealed record AutomationTriggerEvent(
    TenantId TenantId,
    Guid OrderId,
    string TriggerEvent,
    string? ChannelId,
    int HopCount);

public sealed record ExecutedAutomationAction(
    Guid RuleId,
    string RuleName,
    string ActionType,
    string ActionTarget,
    int NextHopCount);

public sealed record AutomationEvaluationResult(
    IReadOnlyList<ExecutedAutomationAction> Actions,
    bool HaltedByHopCap);

public sealed record AutomationExecutionLogDto(
    Guid ExecutionId,
    Guid? RuleId,
    Guid OrderId,
    string TriggerEvent,
    int HopCount,
    string Outcome,
    string Detail,
    DateTimeOffset ExecutedAt,
    string ActorType = ActorTypes.Automation,
    Guid? ActorId = null,
    string? CorrelationId = null,
    string? CausationId = null);

/// <summary>
/// Deep module facade for custom per-tenant order statuses and bounded IF/THEN automations (ADR-004).
/// Enforces a hard hop_count cap (5) and records every evaluation in automation_execution_log.
/// </summary>
public interface IAutomationEngine
{
    Task<CustomOrderStatusDto> UpsertCustomStatusAsync(UpsertCustomStatusCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<CustomOrderStatusDto>> ListCustomStatusesAsync(TenantId tenantId, CancellationToken ct = default);
    Task<AutomationRuleDto> CreateRuleAsync(CreateAutomationRuleCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<AutomationRuleDto>> ListRulesAsync(TenantId tenantId, CancellationToken ct = default);
    Task SetRuleEnabledAsync(TenantId tenantId, Guid ruleId, bool enabled, CancellationToken ct = default);
    Task<AutomationEvaluationResult> EvaluateTriggerAsync(AutomationTriggerEvent trigger, CancellationToken ct = default);
    Task<IReadOnlyList<AutomationExecutionLogDto>> GetOrderExecutionLogAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default);
}
