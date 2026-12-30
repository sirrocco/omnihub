using System.Text.RegularExpressions;
using Dapper;
using OmniHub.Automation.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Automation.Module;

internal sealed partial class AutomationEngine(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider,
    IOperationContext operationContext) : IAutomationEngine
{
    public const int MaxHopCount = 5;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorPattern();

    public async Task<CustomOrderStatusDto> UpsertCustomStatusAsync(
        UpsertCustomStatusCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.StatusCode) || string.IsNullOrWhiteSpace(command.DisplayName))
        {
            throw new ArgumentException("StatusCode and DisplayName are required.", nameof(command));
        }

        var colorHex = (command.ColorHex ?? string.Empty).Trim();
        if (!HexColorPattern().IsMatch(colorHex))
        {
            throw new ArgumentException("ColorHex must be a valid 6-digit hex color (e.g. #2563eb).", nameof(command));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        return await conn.QuerySingleAsync<CustomOrderStatusDto>(
            new CommandDefinition(
                """
                INSERT INTO automation_custom_statuses (tenant_id, status_code, display_name, color_hex, sort_order, updated_at)
                VALUES (@TenantId, @StatusCode, @DisplayName, @ColorHex, @SortOrder, @Now)
                ON CONFLICT (tenant_id, status_code)
                DO UPDATE SET
                    display_name = EXCLUDED.display_name,
                    color_hex = EXCLUDED.color_hex,
                    sort_order = EXCLUDED.sort_order,
                    updated_at = @Now
                RETURNING status_code AS StatusCode, display_name AS DisplayName,
                          color_hex AS ColorHex, sort_order AS SortOrder;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    StatusCode = command.StatusCode.Trim().ToUpperInvariant(),
                    DisplayName = command.DisplayName.Trim(),
                    ColorHex = colorHex,
                    command.SortOrder,
                    Now = timeProvider.GetUtcNow(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CustomOrderStatusDto>> ListCustomStatusesAsync(
        TenantId tenantId,
        CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<CustomOrderStatusDto>(
            new CommandDefinition(
                """
                SELECT status_code AS StatusCode, display_name AS DisplayName,
                       color_hex AS ColorHex, sort_order AS SortOrder
                FROM automation_custom_statuses
                WHERE tenant_id = @TenantId
                ORDER BY sort_order ASC, status_code ASC;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return [.. rows];
    }

    public async Task<AutomationRuleDto> CreateRuleAsync(CreateAutomationRuleCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var ruleId = Guid.CreateVersion7();
        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);

        return await conn.QuerySingleAsync<AutomationRuleDto>(
            new CommandDefinition(
                """
                INSERT INTO automation_rules (
                    rule_id, tenant_id, name, trigger_event, condition_channel_id,
                    action_type, action_target, enabled, created_at
                )
                VALUES (
                    @RuleId, @TenantId, @Name, @TriggerEvent, @ConditionChannelId,
                    @ActionType, @ActionTarget, TRUE, @Now
                )
                RETURNING rule_id AS RuleId, name AS Name, trigger_event AS TriggerEvent,
                          condition_channel_id AS ConditionChannelId, action_type AS ActionType,
                          action_target AS ActionTarget, enabled AS Enabled;
                """,
                new
                {
                    RuleId = ruleId,
                    TenantId = command.TenantId.Value,
                    Name = command.Name.Trim(),
                    TriggerEvent = command.TriggerEvent.Trim(),
                    ConditionChannelId = string.IsNullOrWhiteSpace(command.ConditionChannelId)
                        ? null
                        : command.ConditionChannelId.Trim(),
                    ActionType = command.ActionType.Trim(),
                    ActionTarget = command.ActionTarget.Trim(),
                    Now = timeProvider.GetUtcNow(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AutomationRuleDto>> ListRulesAsync(TenantId tenantId, CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<AutomationRuleDto>(
            new CommandDefinition(
                """
                SELECT rule_id AS RuleId, name AS Name, trigger_event AS TriggerEvent,
                       condition_channel_id AS ConditionChannelId, action_type AS ActionType,
                       action_target AS ActionTarget, enabled AS Enabled
                FROM automation_rules
                WHERE tenant_id = @TenantId
                ORDER BY created_at DESC;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return [.. rows];
    }

    public async Task SetRuleEnabledAsync(TenantId tenantId, Guid ruleId, bool enabled, CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE automation_rules
                SET enabled = @Enabled
                WHERE tenant_id = @TenantId AND rule_id = @RuleId;
                """,
                new { TenantId = tenantId.Value, RuleId = ruleId, Enabled = enabled },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<AutomationEvaluationResult> EvaluateTriggerAsync(
        AutomationTriggerEvent trigger,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        if (trigger.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(trigger));
        }

        var now = timeProvider.GetUtcNow();
        await using var conn = await dbRouter.OpenConnectionAsync(trigger.TenantId, ct).ConfigureAwait(false);

        var provenance = operationContext.CaptureProvenance(fallbackWhenSystem: ActorType.Automation);
        var actorType = provenance.ActorType;
        var actorId = provenance.ActorId;
        var correlationId = provenance.CorrelationId;
        var causationId = provenance.CausationId;

        // ADR-004: Hard hop_count cap prevents infinite automation feedback loops.
        if (trigger.HopCount >= MaxHopCount)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO automation_execution_log (
                        execution_id, tenant_id, rule_id, order_id, trigger_event, hop_count, outcome, detail, executed_at,
                        actor_type, actor_id, correlation_id, causation_id
                    )
                    VALUES (
                        @ExecutionId, @TenantId, NULL, @OrderId, @TriggerEvent, @HopCount,
                        'BLOCKED_HOP_CAP', @Detail, @Now,
                        @ActorType, @ActorId, @CorrelationId, @CausationId
                    );
                    """,
                    new
                    {
                        ExecutionId = Guid.CreateVersion7(),
                        TenantId = trigger.TenantId.Value,
                        trigger.OrderId,
                        trigger.TriggerEvent,
                        trigger.HopCount,
                        Detail = $"Halted automation cascade at hop {trigger.HopCount} (max {MaxHopCount}).",
                        Now = now,
                        ActorType = actorType,
                        ActorId = actorId,
                        CorrelationId = correlationId,
                        CausationId = causationId,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);

            return new AutomationEvaluationResult([], HaltedByHopCap: true);
        }

        var matchingRules = (await conn.QueryAsync<AutomationRuleDto>(
            new CommandDefinition(
                """
                SELECT rule_id AS RuleId, name AS Name, trigger_event AS TriggerEvent,
                       condition_channel_id AS ConditionChannelId, action_type AS ActionType,
                       action_target AS ActionTarget, enabled AS Enabled
                FROM automation_rules
                WHERE tenant_id = @TenantId
                  AND enabled = TRUE
                  AND trigger_event = @TriggerEvent
                  AND (condition_channel_id IS NULL OR condition_channel_id = @ChannelId)
                ORDER BY created_at ASC;
                """,
                new
                {
                    TenantId = trigger.TenantId.Value,
                    trigger.TriggerEvent,
                    trigger.ChannelId,
                },
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        var actions = new List<ExecutedAutomationAction>(matchingRules.Length);
        var nextHop = trigger.HopCount + 1;

        foreach (var rule in matchingRules)
        {
            actions.Add(new ExecutedAutomationAction(rule.RuleId, rule.Name, rule.ActionType, rule.ActionTarget, nextHop));

            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO automation_execution_log (
                        execution_id, tenant_id, rule_id, order_id, trigger_event, hop_count, outcome, detail, executed_at,
                        actor_type, actor_id, correlation_id, causation_id
                    )
                    VALUES (
                        @ExecutionId, @TenantId, @RuleId, @OrderId, @TriggerEvent, @HopCount,
                        'EXECUTED', @Detail, @Now,
                        @ActorType, @ActorId, @CorrelationId, @CausationId
                    );
                    """,
                    new
                    {
                        ExecutionId = Guid.CreateVersion7(),
                        TenantId = trigger.TenantId.Value,
                        rule.RuleId,
                        trigger.OrderId,
                        trigger.TriggerEvent,
                        trigger.HopCount,
                        Detail = $"{rule.Name}: {rule.ActionType} -> {rule.ActionTarget}",
                        Now = now,
                        ActorType = actorType,
                        ActorId = actorId,
                        CorrelationId = correlationId,
                        CausationId = causationId,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        return new AutomationEvaluationResult(actions, HaltedByHopCap: false);
    }

    public async Task<IReadOnlyList<AutomationExecutionLogDto>> GetOrderExecutionLogAsync(
        TenantId tenantId,
        Guid orderId,
        CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ExecutionLogRow>(
            new CommandDefinition(
                """
                SELECT execution_id AS ExecutionId, rule_id AS RuleId, order_id AS OrderId,
                       trigger_event AS TriggerEvent, hop_count AS HopCount, outcome AS Outcome,
                       detail AS Detail, executed_at AS ExecutedAt,
                       actor_type AS ActorType, actor_id AS ActorId,
                       correlation_id AS CorrelationId, causation_id AS CausationId
                FROM automation_execution_log
                WHERE tenant_id = @TenantId AND order_id = @OrderId
                ORDER BY executed_at DESC
                LIMIT 200;
                """,
                new { TenantId = tenantId.Value, OrderId = orderId },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(r => new AutomationExecutionLogDto(
            r.ExecutionId,
            r.RuleId,
            r.OrderId,
            r.TriggerEvent,
            r.HopCount,
            r.Outcome,
            r.Detail,
            new DateTimeOffset(DateTime.SpecifyKind(r.ExecutedAt, DateTimeKind.Utc)),
            r.ActorType,
            r.ActorId,
            r.CorrelationId,
            r.CausationId)).ToArray();
    }

    private sealed record ExecutionLogRow(
        Guid ExecutionId,
        Guid? RuleId,
        Guid OrderId,
        string TriggerEvent,
        int HopCount,
        string Outcome,
        string Detail,
        DateTime ExecutedAt,
        string ActorType,
        Guid? ActorId,
        string? CorrelationId,
        string? CausationId);
}
