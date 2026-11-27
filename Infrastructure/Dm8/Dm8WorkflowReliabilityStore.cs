using System.Data;
using System.Data.Common;
using Dm;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Reliability;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Infrastructure.Dm8;

public sealed class Dm8WorkflowReliabilityStore : IWorkflowReliabilityStore
{
    private readonly Dm8Options _options;
    private readonly string? _connectionString;
    private readonly string _callbackTable;
    private readonly string _businessTable;
    private readonly string _leaseTable;
    private readonly string _definitionTable;
    private readonly string _actionTable;

    public Dm8WorkflowReliabilityStore(IOptions<Dm8Options> options)
    {
        _options = options.Value;
        _connectionString = NormalizeConnectionString(_options);
        var schema = BuildSchemaPrefix(_options.Schema);
        _callbackTable = $"{schema}WORKFLOW_CALLBACK_EVENT";
        _businessTable = $"{schema}WORKFLOW_BUSINESS_INSTANCE";
        _leaseTable = $"{schema}WORKFLOW_CALLBACK_LEASE";
        _definitionTable = $"{schema}WORKFLOW_DEFINITION_CONFIG";
        _actionTable = $"{schema}WORKFLOW_TASK_ACTION";
    }

    public async Task PingAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = "SELECT 1 FROM DUAL";
        await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<BusinessReservation> ReserveBusinessAsync(
        ReserveBusinessCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.RequestId))
            throw new ArgumentException("RequestId is required.", nameof(command));

        var sameRequest = await GetBusinessByRequestIdAsync(
            command.BusinessId, command.RequestId, cancellationToken);
        if (sameRequest != null)
            return new BusinessReservation(false, sameRequest);

        var latest = await GetBusinessByBusinessIdAsync(
            command.BusinessId, cancellationToken);
        if (latest != null && IsActive(latest.FlowState))
            return new BusinessReservation(false, latest);
        var approvalRound = (latest?.ApprovalRound ?? 0) + 1;

        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var insert = connection.CreateCommand();
            Configure(insert);
            insert.CommandText = $@"
INSERT INTO {_businessTable}
(
    BUSINESS_ID, REQUEST_ID, APPROVAL_ROUND,
    BUSINESS_TYPE, BUSINESS_TITLE, CREATED_BY, CREATED_BY_NAME,
    PROCESS_DEFINITION_KEY, FLOW_STATE, CALLBACK_STATE,
    CALLBACK_CONFIG_SNAPSHOT, RECOMMENDED_ASSIGNEES_SNAPSHOT,
    NODE_DESCRIPTIONS_SNAPSHOT, ROW_VERSION, DATA_VERSION,
    CREATED_AT, UPDATED_AT
)
VALUES
(
    :business_id, :request_id, :approval_round,
    :business_type, :business_title, :created_by, :created_by_name,
    :definition_key, 'starting', 'not_requested', :callback_snapshot,
    :recommended_snapshot, :exception_snapshot, 0, 0,
    CURRENT_TIMESTAMP, CURRENT_TIMESTAMP
)";
            AddParameter(insert, "business_id", command.BusinessId);
            AddParameter(insert, "request_id", command.RequestId);
            AddParameter(insert, "approval_round", approvalRound);
            AddParameter(insert, "business_type", command.BusinessType);
            AddParameter(insert, "business_title", command.BusinessTitle);
            AddParameter(insert, "created_by", command.CreatedBy);
            AddParameter(insert, "created_by_name", command.CreatedByName);
            AddParameter(insert, "definition_key", command.ProcessDefinitionKey);
            AddParameter(insert, "callback_snapshot", command.CallbackConfigSnapshot, DbType.String);
            AddParameter(insert, "recommended_snapshot", command.RecommendedAssigneesSnapshot, DbType.String);
            AddParameter(insert, "exception_snapshot", command.NodeDescriptionsSnapshot, DbType.String);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            var existing = await GetBusinessByRequestIdAsync(
                               command.BusinessId,
                               command.RequestId,
                               cancellationToken)
                           ?? await GetBusinessByBusinessIdAsync(
                               command.BusinessId,
                               cancellationToken);
            if (existing != null
                && (string.Equals(existing.RequestId, command.RequestId, StringComparison.Ordinal)
                    || IsActive(existing.FlowState)))
                return new BusinessReservation(false, existing);
            throw;
        }

        var created = await GetBusinessByBusinessIdAsync(
            command.BusinessId,
            cancellationToken);
        return new BusinessReservation(true, created!);
    }

    public async Task BindStartedProcessAsync(
        string businessId,
        string requestId,
        string processInstanceId,
        int? processDefinitionVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_businessTable}
SET PROCESS_INSTANCE_ID = :process_instance_id,
    PROCESS_DEFINITION_VERSION = :definition_version,
    FLOW_STATE = 'running',
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1,
    DATA_VERSION = DATA_VERSION + 1
WHERE BUSINESS_ID = :business_id
  AND REQUEST_ID = :request_id
  AND FLOW_STATE IN ('starting', 'reconcile_required')
  AND PROCESS_INSTANCE_ID IS NULL";
        AddParameter(command, "process_instance_id", processInstanceId);
        AddParameter(command, "definition_version", processDefinitionVersion);
        AddParameter(command, "business_id", businessId);
        AddParameter(command, "request_id", requestId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                $"Unable to bind started process for business '{businessId}'.");
    }

    public async Task MarkBusinessFlowStateAsync(
        string businessId,
        string flowState,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_businessTable}
SET FLOW_STATE = :flow_state,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE ID = (
    SELECT MAX(ID) FROM {_businessTable}
    WHERE BUSINESS_ID = :business_id
)";
        AddParameter(command, "flow_state", flowState);
        AddParameter(command, "business_id", businessId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryMarkProcessCompletedAsync(
        string processInstanceId,
        DateTime completedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_businessTable}
SET FLOW_STATE = 'completed',
    COMPLETED_AT = COALESCE(COMPLETED_AT, :completed_at),
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1,
    DATA_VERSION = DATA_VERSION + 1
WHERE PROCESS_INSTANCE_ID = :process_instance_id
  AND FLOW_STATE IN ('running', 'reconcile_required')";
        AddParameter(command, "completed_at", completedAt, DbType.DateTime);
        AddParameter(command, "process_instance_id", processInstanceId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task UpdateRecommendedAssigneesSnapshotAsync(
        string businessId,
        string snapshotJson,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_businessTable}
SET RECOMMENDED_ASSIGNEES_SNAPSHOT = :snapshot,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1,
    DATA_VERSION = DATA_VERSION + 1
WHERE ID = (
    SELECT MAX(ID) FROM {_businessTable}
    WHERE BUSINESS_ID = :business_id
)";
        AddParameter(command, "snapshot", snapshotJson, DbType.String);
        AddParameter(command, "business_id", businessId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                $"Business binding not found: {businessId}.");
    }

    public async Task MarkBusinessCallbackStateAsync(
        string processInstanceId,
        string callbackState,
        bool flowCompleted,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_businessTable}
SET CALLBACK_STATE = :callback_state,
    FLOW_STATE = CASE WHEN :flow_completed = 1 THEN 'completed' ELSE FLOW_STATE END,
    COMPLETED_AT = CASE
        WHEN :flow_completed = 1 AND COMPLETED_AT IS NULL THEN CURRENT_TIMESTAMP
        ELSE COMPLETED_AT
    END,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1,
    DATA_VERSION = DATA_VERSION + 1
WHERE PROCESS_INSTANCE_ID = :process_instance_id";
        AddParameter(command, "callback_state", callbackState);
        AddParameter(command, "flow_completed", flowCompleted ? 1 : 0);
        AddParameter(command, "process_instance_id", processInstanceId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<WorkflowBusinessInstance?> GetBusinessByProcessInstanceAsync(
        string processInstanceId,
        CancellationToken cancellationToken = default)
        => GetBusinessAsync(
            "PROCESS_INSTANCE_ID",
            "process_instance_id",
            processInstanceId,
            cancellationToken);

    public async Task<IReadOnlyDictionary<string, WorkflowBusinessInstance>>
        GetBusinessesByProcessInstancesAsync(
            IReadOnlyCollection<string> processInstanceIds,
            CancellationToken cancellationToken = default)
    {
        var ids = processInstanceIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Take(100)
            .ToList() ?? new List<string>();
        if (ids.Count == 0)
            return new Dictionary<string, WorkflowBusinessInstance>();

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        var parameters = ids.Select((_, index) => $":process_id_{index}")
            .ToList();
        command.CommandText = $@"
        SELECT ID, BUSINESS_ID, REQUEST_ID, APPROVAL_ROUND,
               BUSINESS_TYPE, BUSINESS_TITLE, CREATED_BY, PROCESS_INSTANCE_ID,
       PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION, FLOW_STATE,
       CALLBACK_STATE, CALLBACK_CONFIG_SNAPSHOT,
       RECOMMENDED_ASSIGNEES_SNAPSHOT, NODE_DESCRIPTIONS_SNAPSHOT,
       ROW_VERSION, DATA_VERSION,
       CREATED_AT, UPDATED_AT, COMPLETED_AT, CREATED_BY_NAME
FROM {_businessTable}
WHERE PROCESS_INSTANCE_ID IN ({string.Join(",", parameters)})";
        for (var index = 0; index < ids.Count; index++)
            AddParameter(command, $"process_id_{index}", ids[index]);

        var result = new Dictionary<string, WorkflowBusinessInstance>(
            StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var instance = ReadBusiness(reader);
            if (!string.IsNullOrWhiteSpace(instance.ProcessInstanceId))
                result[instance.ProcessInstanceId] = instance;
        }
        return result;
    }

    public async Task<(IReadOnlyList<WorkflowBusinessInstance> Items, int Total)> QueryBusinessesAsync(
        WorkflowBusinessQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        var filters = new List<string> { "PROCESS_INSTANCE_ID IS NOT NULL" };
        void Equal(string column, string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            filters.Add($"{column} = :{name}");
            AddParameter(command, name, value);
        }
        Equal("BUSINESS_ID", "business_id", query.BusinessId);
        Equal("BUSINESS_TYPE", "business_type", query.BusinessType);
        Equal("FLOW_STATE", "flow_state", query.FlowState);
        Equal("CREATED_BY", "created_by", query.CreatedBy);
        if (query.CreatedTimeFrom.HasValue)
        {
            filters.Add("CREATED_AT >= :created_from");
            AddParameter(command, "created_from", query.CreatedTimeFrom.Value, DbType.DateTime);
        }
        if (query.CreatedTimeTo.HasValue)
        {
            filters.Add("CREATED_AT <= :created_to");
            AddParameter(command, "created_to", query.CreatedTimeTo.Value, DbType.DateTime);
        }
        var where = string.Join(" AND ", filters);
        command.CommandText = $"SELECT COUNT(*) FROM {_businessTable} WHERE {where}";
        var total = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (query.AfterCreatedAt.HasValue)
        {
            where += " AND (CREATED_AT < :after_time OR (CREATED_AT = :after_time AND PROCESS_INSTANCE_ID > :after_id))";
            AddParameter(command, "after_time", query.AfterCreatedAt.Value, DbType.DateTime);
            AddParameter(command, "after_id", query.AfterProcessInstanceId);
        }
        AddParameter(command, "page_start", Math.Max(0, query.Start));
        AddParameter(command, "page_size", Math.Clamp(query.Size, 1, 100));
        command.CommandText = $@"
SELECT ID, BUSINESS_ID, REQUEST_ID, APPROVAL_ROUND,
       BUSINESS_TYPE, BUSINESS_TITLE, CREATED_BY, PROCESS_INSTANCE_ID,
       PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION, FLOW_STATE,
       CALLBACK_STATE, CALLBACK_CONFIG_SNAPSHOT,
       RECOMMENDED_ASSIGNEES_SNAPSHOT, NODE_DESCRIPTIONS_SNAPSHOT,
       ROW_VERSION, DATA_VERSION,
       CREATED_AT, UPDATED_AT, COMPLETED_AT, CREATED_BY_NAME
FROM {_businessTable}
WHERE {where}
ORDER BY CREATED_AT DESC, PROCESS_INSTANCE_ID ASC
OFFSET :page_start ROWS FETCH NEXT :page_size ROWS ONLY";
        var items = new List<WorkflowBusinessInstance>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(ReadBusiness(reader));
        return (items, total);
    }

    public async Task SaveDefinitionConfigAsync(
        WorkflowDefinitionConfig config,
        CancellationToken cancellationToken = default)
    {
        if (config == null
            || string.IsNullOrWhiteSpace(config.ProcessDefinitionKey)
            || config.ProcessDefinitionVersion < 1
            || string.IsNullOrWhiteSpace(config.ProcessDefinitionId)
            || string.IsNullOrWhiteSpace(config.ContentHash)
            || string.IsNullOrWhiteSpace(config.ConfigJson))
            throw new ArgumentException("Definition config is incomplete.", nameof(config));

        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var insert = connection.CreateCommand();
            Configure(insert);
            insert.CommandText = $@"
INSERT INTO {_definitionTable}
(
    PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION,
    PROCESS_DEFINITION_ID, CONTENT_HASH, CONFIG_JSON,
    DATA_VERSION, CREATED_AT, UPDATED_AT
)
VALUES
(
    :definition_key, :definition_version, :definition_id,
    :content_hash, :config_json, 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP
)";
            AddParameter(insert, "definition_key", config.ProcessDefinitionKey);
            AddParameter(insert, "definition_version", config.ProcessDefinitionVersion);
            AddParameter(insert, "definition_id", config.ProcessDefinitionId);
            AddParameter(insert, "content_hash", config.ContentHash);
            AddParameter(insert, "config_json", config.ConfigJson, DbType.String);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            var existing = await GetDefinitionConfigAsync(
                config.ProcessDefinitionKey,
                config.ProcessDefinitionVersion,
                cancellationToken);
            if (existing != null
                && string.Equals(existing.ContentHash, config.ContentHash,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.ProcessDefinitionId,
                    config.ProcessDefinitionId, StringComparison.Ordinal))
                return;
            throw;
        }
    }

    public async Task<WorkflowDefinitionConfig?> GetDefinitionConfigAsync(
        string processDefinitionKey,
        int processDefinitionVersion,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION,
       PROCESS_DEFINITION_ID, CONTENT_HASH, CONFIG_JSON, DATA_VERSION
FROM {_definitionTable}
WHERE PROCESS_DEFINITION_KEY = :definition_key
  AND PROCESS_DEFINITION_VERSION = :definition_version";
        AddParameter(command, "definition_key", processDefinitionKey);
        AddParameter(command, "definition_version", processDefinitionVersion);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new WorkflowDefinitionConfig
        {
            ProcessDefinitionKey = reader.GetString(0),
            ProcessDefinitionVersion = reader.GetInt32(1),
            ProcessDefinitionId = reader.GetString(2),
            ContentHash = reader.GetString(3),
            ConfigJson = reader.GetString(4),
            DataVersion = reader.GetInt64(5)
        };
    }

    public async Task<WorkflowTaskAction> PrepareTaskActionAsync(
        PrepareTaskActionCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command == null
            || string.IsNullOrWhiteSpace(command.ActionId)
            || string.IsNullOrWhiteSpace(command.IdempotencyKey)
            || string.IsNullOrWhiteSpace(command.BusinessId)
            || string.IsNullOrWhiteSpace(command.ProcessInstanceId)
            || string.IsNullOrWhiteSpace(command.ActionType)
            || string.IsNullOrWhiteSpace(command.OperatorId))
            throw new ArgumentException("Task action is incomplete.", nameof(command));

        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var insert = connection.CreateCommand();
            Configure(insert);
            insert.CommandText = $@"
INSERT INTO {_actionTable}
(
    ACTION_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
    TASK_ID, TASK_DEFINITION_KEY, ACTION_TYPE, OPERATOR_ID,
    REQUEST_JSON, RESULT_STATE, DATA_VERSION, CREATED_AT, UPDATED_AT, NODE_NAME, OPERATOR_NAME
)
VALUES
(
    :action_id, :idempotency_key, :business_id, :process_instance_id,
    :task_id, :task_definition_key, :action_type, :operator_id,
    :request_json, 'prepared', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, :node_name, :operator_name
)";
            AddParameter(insert, "action_id", command.ActionId);
            AddParameter(insert, "idempotency_key", command.IdempotencyKey);
            AddParameter(insert, "business_id", command.BusinessId);
            AddParameter(insert, "process_instance_id", command.ProcessInstanceId);
            AddParameter(insert, "task_id", command.TaskId);
            AddParameter(insert, "task_definition_key", command.TaskDefinitionKey);
            AddParameter(insert, "action_type", command.ActionType);
            AddParameter(insert, "operator_id", command.OperatorId);
            AddParameter(insert, "request_json", command.RequestJson, DbType.String);
            AddParameter(insert, "node_name", command.NodeName);
            AddParameter(insert, "operator_name", command.OperatorName);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            var existing = await GetTaskActionAsync(
                "IDEMPOTENCY_KEY", "idempotency_key",
                command.IdempotencyKey, cancellationToken);
            if (existing != null)
                return existing;
            throw;
        }
        return (await GetTaskActionAsync(
            "ACTION_ID", "action_id", command.ActionId, cancellationToken))!;
    }

    public Task<WorkflowTaskAction?> GetTaskActionByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default)
        => GetTaskActionAsync(
            "IDEMPOTENCY_KEY",
            "idempotency_key",
            idempotencyKey,
            cancellationToken);

    public async Task MarkTaskActionResultAsync(
        string actionId,
        string resultState,
        string flowableResult,
        string? error,
        CancellationToken cancellationToken = default)
    {
        if (resultState is not ("applied" or "failed" or "reconcile_required"))
            throw new ArgumentOutOfRangeException(nameof(resultState));
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_actionTable}
SET RESULT_STATE = :result_state,
    FLOWABLE_RESULT = :flowable_result,
    LAST_ERROR = :last_error,
    DATA_VERSION = DATA_VERSION + 1,
    UPDATED_AT = CURRENT_TIMESTAMP
WHERE ACTION_ID = :action_id
  AND RESULT_STATE IN ('prepared', 'failed', 'reconcile_required')";
        AddParameter(command, "result_state", resultState);
        AddParameter(command, "flowable_result", flowableResult);
        AddParameter(command, "last_error", Truncate(error ?? string.Empty, 4000));
        AddParameter(command, "action_id", actionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<WorkflowCallbackEvent> EnqueueCallbackAsync(
        EnqueueCallbackCommand command,
        CancellationToken cancellationToken = default)
    {
        Validate(command);
        try
        {
            await using var connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            await using var transaction =
                await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                Configure(insert);
                insert.CommandText = $@"
INSERT INTO {_callbackTable}
(
    EVENT_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
    CALLBACK_ACTIVITY_ID, CALLBACK_TYPE, PAYLOAD, STATUS,
    ATTEMPT_COUNT, NEXT_ATTEMPT_AT, CREATED_AT, UPDATED_AT, ROW_VERSION
)
VALUES
(
    :event_id, :idempotency_key, :business_id, :process_instance_id,
    :callback_activity_id, :callback_type, :payload, :status,
    0, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, 0
)";
                AddParameter(insert, "event_id", command.EventId);
                AddParameter(insert, "idempotency_key", command.IdempotencyKey);
                AddParameter(insert, "business_id", command.BusinessId);
                AddParameter(insert, "process_instance_id", command.ProcessInstanceId);
                AddParameter(insert, "callback_activity_id", command.CallbackActivityId);
                AddParameter(insert, "callback_type", command.CallbackType);
                AddParameter(insert, "payload", command.Payload, DbType.String);
                AddParameter(insert, "status", CallbackEventStatus.Pending);
                await insert.ExecuteNonQueryAsync(cancellationToken);

                if (command.CompleteBusinessFlow)
                {
                    await using var updateBusiness = connection.CreateCommand();
                    updateBusiness.Transaction = transaction;
                    Configure(updateBusiness);
                    updateBusiness.CommandText = $@"
UPDATE {_businessTable}
SET CALLBACK_STATE = 'pending',
    FLOW_STATE = 'completed',
    COMPLETED_AT = COALESCE(COMPLETED_AT, CURRENT_TIMESTAMP),
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1,
    DATA_VERSION = DATA_VERSION + 1
WHERE BUSINESS_ID = :business_id
  AND PROCESS_INSTANCE_ID = :process_instance_id";
                    AddParameter(
                        updateBusiness,
                        "business_id",
                        command.BusinessId);
                    AddParameter(
                        updateBusiness,
                        "process_instance_id",
                        command.ProcessInstanceId);
                    if (await updateBusiness.ExecuteNonQueryAsync(
                            cancellationToken) != 1)
                    {
                        throw new DBConcurrencyException(
                            $"Callback business binding not found: {command.BusinessId}.");
                    }
                }
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }
        catch
        {
            var existing = await GetCallbackByIdempotencyKeyAsync(
                command.IdempotencyKey,
                cancellationToken);
            if (existing != null)
                return existing;
            throw;
        }

        return (await GetCallbackByIdempotencyKeyAsync(
            command.IdempotencyKey,
            cancellationToken))!;
    }

    public Task<WorkflowCallbackEvent?> GetCallbackByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default)
        => GetCallbackAsync(
            "IDEMPOTENCY_KEY",
            "idempotency_key",
            idempotencyKey,
            cancellationToken);

    public Task<WorkflowCallbackEvent?> GetCallbackByEventIdAsync(
        string eventId,
        CancellationToken cancellationToken = default)
        => GetCallbackAsync(
            "EVENT_ID",
            "event_id",
            eventId,
            cancellationToken);

    public async Task<(IReadOnlyList<WorkflowCallbackEvent> Items, int Total)>
        QueryCallbacksAsync(
            string? businessId,
            string? processInstanceId,
            string? status,
            string? callbackType,
            int start,
            int size,
            CancellationToken cancellationToken = default)
    {
        start = Math.Max(0, start);
        size = Math.Clamp(size, 1, 100);
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(businessId))
            conditions.Add("BUSINESS_ID = :business_id");
        if (!string.IsNullOrWhiteSpace(processInstanceId))
            conditions.Add("PROCESS_INSTANCE_ID = :process_instance_id");
        if (!string.IsNullOrWhiteSpace(status))
            conditions.Add("STATUS = :status");
        if (!string.IsNullOrWhiteSpace(callbackType))
            conditions.Add("CALLBACK_TYPE = :callback_type");
        var where = conditions.Count == 0
            ? string.Empty
            : "WHERE " + string.Join(" AND ", conditions);

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var count = connection.CreateCommand();
        Configure(count);
        count.CommandText = $"SELECT COUNT(*) FROM {_callbackTable} {where}";
        AddCallbackQueryParameters(
            count, businessId, processInstanceId, status, callbackType);
        var total = Convert.ToInt32(
            await count.ExecuteScalarAsync(cancellationToken));

        await using var query = connection.CreateCommand();
        Configure(query);
        query.CommandText = $@"
SELECT EVENT_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
       CALLBACK_ACTIVITY_ID, CALLBACK_TYPE, PAYLOAD, STATUS,
       ATTEMPT_COUNT, NEXT_ATTEMPT_AT, LEASE_OWNER, LEASE_UNTIL,
       LAST_HTTP_STATUS, LAST_ERROR, CREATED_AT, UPDATED_AT,
       CONFIRMED_AT, COMPLETED_AT, ROW_VERSION
FROM {_callbackTable}
{where}
ORDER BY CREATED_AT DESC
OFFSET {start} ROWS FETCH NEXT {size} ROWS ONLY";
        AddCallbackQueryParameters(
            query, businessId, processInstanceId, status, callbackType);
        var items = new List<WorkflowCallbackEvent>();
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(ReadCallback(reader));
        return (items, total);
    }

    public async Task<IReadOnlyList<WorkflowCallbackEvent>> LeaseCallbacksAsync(
        string workerId,
        int batchSize,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            throw new ArgumentException("Worker id is required.", nameof(workerId));

        batchSize = Math.Clamp(batchSize, 1, 100);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var candidates = new List<(string EventId, long RowVersion)>();
        await using (var select = connection.CreateCommand())
        {
            Configure(select);
            select.CommandText = $@"
SELECT EVENT_ID, ROW_VERSION
FROM {_callbackTable}
WHERE
(
    (
        STATUS IN ('pending', 'retry_waiting')
        AND NEXT_ATTEMPT_AT <= CURRENT_TIMESTAMP
        AND (LEASE_UNTIL IS NULL OR LEASE_UNTIL < CURRENT_TIMESTAMP)
    )
    OR
    (
        STATUS = 'processing'
        AND LEASE_UNTIL < CURRENT_TIMESTAMP
    )
)
ORDER BY CREATED_AT
FETCH FIRST {batchSize} ROWS ONLY";
            await using var reader =
                await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                candidates.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        if (candidates.Count == 0)
            return Array.Empty<WorkflowCallbackEvent>();

        var leaseUntil = DateTime.Now.Add(leaseDuration);
        var claimedIds = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (await TryClaimCallbackOnConnectionAsync(
                    connection,
                    candidate.EventId,
                    candidate.RowVersion,
                    workerId,
                    leaseUntil,
                    cancellationToken))
            {
                claimedIds.Add(candidate.EventId);
            }
        }

        if (claimedIds.Count == 0)
            return Array.Empty<WorkflowCallbackEvent>();

        return await GetCallbacksByEventIdsOnConnectionAsync(
            connection,
            claimedIds,
            workerId,
            cancellationToken);
    }

    public async Task<bool> RenewCallbackLeaseAsync(
        string eventId,
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventId)
            || string.IsNullOrWhiteSpace(workerId))
            throw new ArgumentException("Callback lease identity is required.");

        var leaseUntil = DateTime.Now.Add(leaseDuration);
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var updateEvent = connection.CreateCommand();
            updateEvent.Transaction = transaction;
            Configure(updateEvent);
            updateEvent.CommandText = $@"
UPDATE {_callbackTable}
SET LEASE_UNTIL = :lease_until,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE EVENT_ID = :event_id
  AND STATUS = '{CallbackEventStatus.Processing}'
  AND LEASE_OWNER = :lease_owner";
            AddParameter(updateEvent, "lease_until", leaseUntil, DbType.DateTime);
            AddParameter(updateEvent, "event_id", eventId);
            AddParameter(updateEvent, "lease_owner", workerId);
            if (await updateEvent.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await using var updateLease = connection.CreateCommand();
            updateLease.Transaction = transaction;
            Configure(updateLease);
            updateLease.CommandText = $@"
UPDATE {_leaseTable}
SET LEASE_UNTIL = :lease_until
WHERE EVENT_ID = :event_id
  AND LEASE_OWNER = :lease_owner";
            AddParameter(updateLease, "lease_until", leaseUntil, DbType.DateTime);
            AddParameter(updateLease, "event_id", eventId);
            AddParameter(updateLease, "lease_owner", workerId);
            if (await updateLease.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<CallbackQueueSnapshot> GetCallbackQueueSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT
    SUM(CASE WHEN STATUS = 'pending' THEN 1 ELSE 0 END),
    SUM(CASE WHEN STATUS = 'processing' THEN 1 ELSE 0 END),
    SUM(CASE WHEN STATUS = 'retry_waiting' THEN 1 ELSE 0 END),
    SUM(CASE WHEN STATUS = 'succeeded' THEN 1 ELSE 0 END),
    SUM(CASE WHEN STATUS = 'dead_letter' THEN 1 ELSE 0 END),
    SUM(CASE WHEN STATUS = 'cancelled' THEN 1 ELSE 0 END),
    MIN(CASE
        WHEN STATUS IN ('pending', 'retry_waiting') THEN CREATED_AT
        ELSE NULL
    END)
FROM {_callbackTable}";
        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new CallbackQueueSnapshot();

        return new CallbackQueueSnapshot
        {
            Pending = reader.IsDBNull(0) ? 0 : Convert.ToInt64(reader.GetValue(0)),
            Processing = reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1)),
            RetryWaiting = reader.IsDBNull(2) ? 0 : Convert.ToInt64(reader.GetValue(2)),
            Succeeded = reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetValue(3)),
            DeadLetter = reader.IsDBNull(4) ? 0 : Convert.ToInt64(reader.GetValue(4)),
            Cancelled = reader.IsDBNull(5) ? 0 : Convert.ToInt64(reader.GetValue(5)),
            OldestPendingCreatedAt =
                reader.IsDBNull(6) ? null : reader.GetDateTime(6)
        };
    }

    private async Task<IReadOnlyList<WorkflowCallbackEvent>> GetCallbacksByEventIdsOnConnectionAsync(
        DmConnection connection,
        IReadOnlyList<string> eventIds,
        string workerId,
        CancellationToken cancellationToken)
    {
        var parameters = string.Join(",", eventIds.Select((_, idx) => $":id_{idx}"));
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT EVENT_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
       CALLBACK_ACTIVITY_ID, CALLBACK_TYPE, PAYLOAD, STATUS,
       ATTEMPT_COUNT, NEXT_ATTEMPT_AT, LEASE_OWNER, LEASE_UNTIL,
       LAST_HTTP_STATUS, LAST_ERROR, CREATED_AT, UPDATED_AT,
       CONFIRMED_AT, COMPLETED_AT, ROW_VERSION
FROM {_callbackTable}
WHERE EVENT_ID IN ({parameters})
  AND LEASE_OWNER = :lease_owner";
        for (var i = 0; i < eventIds.Count; i++)
            AddParameter(command, $"id_{i}", eventIds[i]);
        AddParameter(command, "lease_owner", workerId);

        var byId = new Dictionary<string, WorkflowCallbackEvent>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = ReadCallback(reader);
            byId[item.EventId] = item;
        }

        var ordered = new List<WorkflowCallbackEvent>(byId.Count);
        foreach (var id in eventIds)
        {
            if (byId.TryGetValue(id, out var item))
                ordered.Add(item);
        }
        return ordered;
    }

    private async Task<bool> TryClaimCallbackOnConnectionAsync(
        DmConnection connection,
        string eventId,
        long expectedRowVersion,
        string workerId,
        DateTime leaseUntil,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var deleteExpired = connection.CreateCommand())
            {
                deleteExpired.Transaction = transaction;
                Configure(deleteExpired);
                deleteExpired.CommandText = $@"
DELETE FROM {_leaseTable}
WHERE EVENT_ID = :event_id
  AND LEASE_UNTIL < CURRENT_TIMESTAMP";
                AddParameter(deleteExpired, "event_id", eventId);
                await deleteExpired.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var insertLease = connection.CreateCommand())
            {
                insertLease.Transaction = transaction;
                Configure(insertLease);
                insertLease.CommandText = $@"
INSERT INTO {_leaseTable}
    (EVENT_ID, LEASE_OWNER, LEASE_UNTIL, CREATED_AT)
VALUES
    (:event_id, :lease_owner, :lease_until, CURRENT_TIMESTAMP)";
                AddParameter(insertLease, "event_id", eventId);
                AddParameter(insertLease, "lease_owner", workerId);
                AddParameter(insertLease, "lease_until", leaseUntil, DbType.DateTime);
                await insertLease.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            Configure(update);
            update.CommandText = $@"
UPDATE {_callbackTable}
SET STATUS = '{CallbackEventStatus.Processing}',
    LEASE_OWNER = :lease_owner,
    LEASE_UNTIL = :lease_until,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE EVENT_ID = :event_id
  AND ROW_VERSION = :expected_row_version
  AND
  (
      (
          STATUS IN ('pending', 'retry_waiting')
          AND NEXT_ATTEMPT_AT <= CURRENT_TIMESTAMP
          AND (LEASE_UNTIL IS NULL OR LEASE_UNTIL < CURRENT_TIMESTAMP)
      )
      OR
      (
          STATUS = 'processing'
          AND LEASE_UNTIL < CURRENT_TIMESTAMP
      )
  )";
            AddParameter(update, "lease_owner", workerId);
            AddParameter(update, "lease_until", leaseUntil, DbType.DateTime);
            AddParameter(update, "event_id", eventId);
            AddParameter(update, "expected_row_version", expectedRowVersion);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
    }

    public async Task MarkCallbackSucceededAsync(
        string eventId,
        string workerId,
        int httpStatus,
        CancellationToken cancellationToken = default)
    {
        var affected = await UpdateLeasedCallbackAsync(
            eventId,
            workerId,
            $@"STATUS = '{CallbackEventStatus.Succeeded}',
                ATTEMPT_COUNT = ATTEMPT_COUNT + 1,
                LAST_HTTP_STATUS = :http_status,
                LAST_ERROR = NULL,
                LEASE_OWNER = NULL,
                LEASE_UNTIL = NULL,
                COMPLETED_AT = CURRENT_TIMESTAMP",
            command => AddParameter(command, "http_status", httpStatus),
            cancellationToken);
        if (affected != 1)
            throw new DBConcurrencyException("Callback lease was lost.");
        await DeleteLeaseAsync(eventId, workerId, cancellationToken);
    }

    public async Task MarkCallbackFailedAsync(
        string eventId,
        string workerId,
        CallbackRetryDecision decision,
        int? httpStatus,
        string error,
        CancellationToken cancellationToken = default)
    {
        var affected = await UpdateLeasedCallbackAsync(
            eventId,
            workerId,
            @"STATUS = :next_status,
              ATTEMPT_COUNT = ATTEMPT_COUNT + 1,
              NEXT_ATTEMPT_AT = :next_attempt_at,
              LAST_HTTP_STATUS = :http_status,
              LAST_ERROR = :last_error,
              LEASE_OWNER = NULL,
              LEASE_UNTIL = NULL",
            command =>
            {
                AddParameter(command, "next_status", decision.Status);
                AddParameter(command, "next_attempt_at", decision.NextAttemptAt, DbType.DateTime);
                AddParameter(command, "http_status", httpStatus);
                AddParameter(command, "last_error", Truncate(error, 4000));
            },
            cancellationToken);
        if (affected != 1)
            throw new DBConcurrencyException("Callback lease was lost.");
        await DeleteLeaseAsync(eventId, workerId, cancellationToken);
    }

    public async Task<bool> RetryDeadLetterAsync(
        string eventId,
        CancellationToken cancellationToken = default)
    {
        bool retried;
        await using (var connection = CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            Configure(command);
            command.CommandText = $@"
UPDATE {_callbackTable}
SET STATUS = '{CallbackEventStatus.Pending}',
    ATTEMPT_COUNT = 0,
    NEXT_ATTEMPT_AT = CURRENT_TIMESTAMP,
    LEASE_OWNER = NULL,
    LEASE_UNTIL = NULL,
    LAST_ERROR = NULL,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE EVENT_ID = :event_id
  AND STATUS = '{CallbackEventStatus.DeadLetter}'";
            AddParameter(command, "event_id", eventId);
            retried = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        if (retried)
            await DeleteLeaseAsync(eventId, null, cancellationToken);
        return retried;
    }

    public async Task<bool> CancelDeadLetterAsync(
        string eventId,
        CancellationToken cancellationToken = default)
    {
        bool cancelled;
        await using (var connection = CreateConnection())
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            Configure(command);
            command.CommandText = $@"
UPDATE {_callbackTable}
SET STATUS = '{CallbackEventStatus.Cancelled}',
    NEXT_ATTEMPT_AT = NULL,
    LEASE_OWNER = NULL,
    LEASE_UNTIL = NULL,
    COMPLETED_AT = CURRENT_TIMESTAMP,
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE EVENT_ID = :event_id
  AND STATUS = '{CallbackEventStatus.DeadLetter}'";
            AddParameter(command, "event_id", eventId);
            cancelled = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        if (cancelled)
            await DeleteLeaseAsync(eventId, null, cancellationToken);
        return cancelled;
    }

    public async Task<WorkflowBusinessInstance?> GetBusinessByBusinessIdAsync(
        string businessId,
        CancellationToken cancellationToken)
        => await GetBusinessAsync(
            "BUSINESS_ID",
            "business_id",
            businessId,
            cancellationToken,
            "APPROVAL_ROUND DESC");

    public async Task<WorkflowBusinessInstance?> GetBusinessByRequestIdAsync(
        string businessId,
        string requestId,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT ID, BUSINESS_ID, REQUEST_ID, APPROVAL_ROUND,
       BUSINESS_TYPE, BUSINESS_TITLE, CREATED_BY, PROCESS_INSTANCE_ID,
       PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION, FLOW_STATE,
       CALLBACK_STATE, CALLBACK_CONFIG_SNAPSHOT,
       RECOMMENDED_ASSIGNEES_SNAPSHOT, NODE_DESCRIPTIONS_SNAPSHOT,
       ROW_VERSION, DATA_VERSION, CREATED_AT, UPDATED_AT, COMPLETED_AT, CREATED_BY_NAME
FROM {_businessTable}
WHERE BUSINESS_ID = :business_id AND REQUEST_ID = :request_id";
        AddParameter(command, "business_id", businessId);
        AddParameter(command, "request_id", requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadBusiness(reader) : null;
    }

    private async Task<WorkflowTaskAction?> GetTaskActionAsync(
        string column,
        string parameterName,
        string value,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT ACTION_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
       TASK_ID, TASK_DEFINITION_KEY, ACTION_TYPE, OPERATOR_ID,
       REQUEST_JSON, RESULT_STATE, FLOWABLE_RESULT, LAST_ERROR, DATA_VERSION,
       NODE_NAME, OPERATOR_NAME, UPDATED_AT
FROM {_actionTable}
WHERE {column} = :{parameterName}";
        AddParameter(command, parameterName, value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTaskAction(reader) : null;
    }

    private static WorkflowTaskAction ReadTaskAction(DbDataReader reader)
        => new()
        {
            ActionId = reader.GetString(0),
            IdempotencyKey = reader.GetString(1),
            BusinessId = reader.GetString(2),
            ProcessInstanceId = reader.GetString(3),
            TaskId = GetNullableString(reader, 4),
            TaskDefinitionKey = GetNullableString(reader, 5),
            ActionType = reader.GetString(6),
            OperatorId = reader.GetString(7),
            RequestJson = GetNullableString(reader, 8),
            ResultState = reader.GetString(9),
            FlowableResult = GetNullableString(reader, 10),
            LastError = GetNullableString(reader, 11),
            DataVersion = reader.GetInt64(12),
            NodeName = GetNullableString(reader, 13),
            OperatorName = GetNullableString(reader, 14),
            UpdatedAt = reader.GetDateTime(15)
        };

    public async Task<IReadOnlyList<WorkflowTaskAction>> GetProcessTaskActionsAsync(
        string processInstanceId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT ACTION_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
       TASK_ID, TASK_DEFINITION_KEY, ACTION_TYPE, OPERATOR_ID,
       REQUEST_JSON, RESULT_STATE, FLOWABLE_RESULT, LAST_ERROR, DATA_VERSION,
       NODE_NAME, OPERATOR_NAME, UPDATED_AT
FROM {_actionTable}
WHERE PROCESS_INSTANCE_ID = :process_id
  AND TASK_ID IS NOT NULL
  AND ACTION_TYPE IN ('complete', 'reject', 'reassign')";
        AddParameter(command, "process_id", processInstanceId);
        var actions = new List<WorkflowTaskAction>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            actions.Add(ReadTaskAction(reader));
        return actions;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetKnownUserNamesAsync(
        IReadOnlyCollection<string> userIds,
        CancellationToken cancellationToken = default)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (userIds.Count == 0) return names;
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        foreach (var ids in userIds.Chunk(200))
        {
            await using var command = connection.CreateCommand();
            Configure(command);
            var creatorParameters = string.Join(",", ids.Select((_, index) => $":creator_{index}"));
            var operatorParameters = string.Join(",", ids.Select((_, index) => $":actor_{index}"));
            command.CommandText = $@"
SELECT USER_ID, USER_NAME
FROM (
    SELECT USER_ID, USER_NAME,
           ROW_NUMBER() OVER (PARTITION BY USER_ID ORDER BY OBSERVED_AT DESC, SOURCE_PRIORITY DESC, USER_NAME) AS ROW_NUM
    FROM (
        SELECT CREATED_BY AS USER_ID, CREATED_BY_NAME AS USER_NAME, CREATED_AT AS OBSERVED_AT, 0 AS SOURCE_PRIORITY
        FROM {_businessTable}
        WHERE CREATED_BY IN ({creatorParameters}) AND CREATED_BY_NAME IS NOT NULL AND PROCESS_INSTANCE_ID IS NOT NULL
        UNION ALL
        SELECT OPERATOR_ID AS USER_ID, OPERATOR_NAME AS USER_NAME, CREATED_AT AS OBSERVED_AT, 1 AS SOURCE_PRIORITY
        FROM {_actionTable}
        WHERE OPERATOR_ID IN ({operatorParameters}) AND OPERATOR_NAME IS NOT NULL
          AND RESULT_STATE = 'applied' AND TASK_ID IS NOT NULL
    ) observed
) ranked
WHERE ROW_NUM = 1";
            for (var index = 0; index < ids.Length; index++)
                AddParameter(command, $"creator_{index}", ids[index]);
            for (var index = 0; index < ids.Length; index++)
                AddParameter(command, $"actor_{index}", ids[index]);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                names.TryAdd(reader.GetString(0), reader.GetString(1));
        }
        return names;
    }

    private async Task<WorkflowBusinessInstance?> GetBusinessAsync(
        string column,
        string parameterName,
        string value,
        CancellationToken cancellationToken,
        string? orderBy = null)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT ID, BUSINESS_ID, REQUEST_ID, APPROVAL_ROUND,
       BUSINESS_TYPE, BUSINESS_TITLE, CREATED_BY, PROCESS_INSTANCE_ID,
       PROCESS_DEFINITION_KEY, PROCESS_DEFINITION_VERSION, FLOW_STATE,
       CALLBACK_STATE, CALLBACK_CONFIG_SNAPSHOT,
       RECOMMENDED_ASSIGNEES_SNAPSHOT, NODE_DESCRIPTIONS_SNAPSHOT,
       ROW_VERSION, DATA_VERSION,
       CREATED_AT, UPDATED_AT, COMPLETED_AT, CREATED_BY_NAME
FROM {_businessTable}
WHERE {column} = :{parameterName}
{(string.IsNullOrWhiteSpace(orderBy) ? string.Empty : $"ORDER BY {orderBy}")}";
        AddParameter(command, parameterName, value);
        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadBusiness(reader)
            : null;
    }

    private async Task<WorkflowCallbackEvent?> GetCallbackAsync(
        string column,
        string parameterName,
        string value,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
SELECT EVENT_ID, IDEMPOTENCY_KEY, BUSINESS_ID, PROCESS_INSTANCE_ID,
       CALLBACK_ACTIVITY_ID, CALLBACK_TYPE, PAYLOAD, STATUS,
       ATTEMPT_COUNT, NEXT_ATTEMPT_AT, LEASE_OWNER, LEASE_UNTIL,
       LAST_HTTP_STATUS, LAST_ERROR, CREATED_AT, UPDATED_AT,
       CONFIRMED_AT, COMPLETED_AT, ROW_VERSION
FROM {_callbackTable}
WHERE {column} = :{parameterName}";
        AddParameter(command, parameterName, value);
        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadCallback(reader)
            : null;
    }

    private async Task<int> UpdateLeasedCallbackAsync(
        string eventId,
        string workerId,
        string setClause,
        Action<DbCommand> addParameters,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
UPDATE {_callbackTable}
SET {setClause},
    UPDATED_AT = CURRENT_TIMESTAMP,
    ROW_VERSION = ROW_VERSION + 1
WHERE EVENT_ID = :event_id
  AND STATUS = '{CallbackEventStatus.Processing}'
  AND LEASE_OWNER = :lease_owner";
        AddParameter(command, "event_id", eventId);
        AddParameter(command, "lease_owner", workerId);
        addParameters(command);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private DmConnection CreateConnection()
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
            throw new InvalidOperationException("Dm8 connection string is required.");
        return new DmConnection(_connectionString);
    }

    private static string? NormalizeConnectionString(Dm8Options options)
    {
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
            return null;

        var raw = options.ConnectionString.Trim().TrimEnd(';');
        var sb = new System.Text.StringBuilder(raw);
        if (!raw.Contains("connPooling=", StringComparison.OrdinalIgnoreCase))
            sb.Append(";connPooling=true");
        if (!raw.Contains("connPoolSize=", StringComparison.OrdinalIgnoreCase))
            sb.Append(";connPoolSize=").Append(Math.Clamp(options.ConnectionPoolSize, 10, 2000));
        if (!raw.Contains("connPoolTimeout=", StringComparison.OrdinalIgnoreCase))
            sb.Append(";connPoolTimeout=").Append(Math.Clamp(options.ConnectionPoolTimeoutMilliseconds, 1000, 300000));
        return sb.ToString();
    }

    private async Task DeleteLeaseAsync(
        string eventId,
        string? workerId,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command);
        command.CommandText = $@"
DELETE FROM {_leaseTable}
WHERE EVENT_ID = :event_id
  AND (:lease_owner IS NULL OR LEASE_OWNER = :lease_owner)";
        AddParameter(command, "event_id", eventId);
        AddParameter(command, "lease_owner", workerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private void Configure(DbCommand command)
        => command.CommandTimeout = _options.CommandTimeoutSeconds;

    private static void AddCallbackQueryParameters(
        DbCommand command,
        string? businessId,
        string? processInstanceId,
        string? status,
        string? callbackType)
    {
        if (!string.IsNullOrWhiteSpace(businessId))
            AddParameter(command, "business_id", businessId);
        if (!string.IsNullOrWhiteSpace(processInstanceId))
            AddParameter(command, "process_instance_id", processInstanceId);
        if (!string.IsNullOrWhiteSpace(status))
            AddParameter(command, "status", status);
        if (!string.IsNullOrWhiteSpace(callbackType))
            AddParameter(command, "callback_type", callbackType);
    }

    private static void AddParameter(
        DbCommand command,
        string name,
        object? value,
        DbType? dbType = null)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        if (dbType.HasValue)
            parameter.DbType = dbType.Value;
        command.Parameters.Add(parameter);
    }

    private static WorkflowCallbackEvent ReadCallback(DbDataReader reader)
        => new()
        {
            EventId = reader.GetString(0),
            IdempotencyKey = reader.GetString(1),
            BusinessId = reader.GetString(2),
            ProcessInstanceId = reader.GetString(3),
            CallbackActivityId = reader.GetString(4),
            CallbackType = reader.GetString(5),
            Payload = reader.GetString(6),
            Status = reader.GetString(7),
            AttemptCount = reader.GetInt32(8),
            NextAttemptAt = GetNullableDateTime(reader, 9),
            LeaseOwner = GetNullableString(reader, 10),
            LeaseUntil = GetNullableDateTime(reader, 11),
            LastHttpStatus = reader.IsDBNull(12) ? null : reader.GetInt32(12),
            LastError = GetNullableString(reader, 13),
            CreatedAt = reader.GetDateTime(14),
            UpdatedAt = reader.GetDateTime(15),
            ConfirmedAt = GetNullableDateTime(reader, 16),
            CompletedAt = GetNullableDateTime(reader, 17),
            RowVersion = reader.GetInt64(18)
        };

    private static WorkflowBusinessInstance ReadBusiness(DbDataReader reader)
        => new()
        {
            Id = reader.GetInt64(0),
            BusinessId = reader.GetString(1),
            RequestId = reader.GetString(2),
            ApprovalRound = reader.GetInt32(3),
            BusinessType = reader.GetString(4),
            BusinessTitle = GetNullableString(reader, 5),
            CreatedBy = GetNullableString(reader, 6),
            ProcessInstanceId = GetNullableString(reader, 7),
            ProcessDefinitionKey = reader.GetString(8),
            ProcessDefinitionVersion =
                reader.IsDBNull(9) ? null : reader.GetInt32(9),
            FlowState = reader.GetString(10),
            CallbackState = reader.GetString(11),
            CallbackConfigSnapshot = GetNullableString(reader, 12),
            RecommendedAssigneesSnapshot = GetNullableString(reader, 13),
            NodeDescriptionsSnapshot = GetNullableString(reader, 14),
            RowVersion = reader.GetInt64(15),
            DataVersion = reader.GetInt64(16),
            CreatedAt = reader.GetDateTime(17),
            UpdatedAt = reader.GetDateTime(18),
            CompletedAt = GetNullableDateTime(reader, 19),
            CreatedByName = GetNullableString(reader, 20)
        };

    private static bool IsActive(string flowState)
        => flowState is "starting" or "running" or "reconcile_required";

    private static string? GetNullableString(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime? GetNullableDateTime(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);

    private static string BuildSchemaPrefix(string? schema)
        => string.IsNullOrWhiteSpace(schema)
            ? string.Empty
            : $"{ValidateIdentifier(schema)}.";

    private static string ValidateIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)
            || identifier.Any(character =>
                !(char.IsLetterOrDigit(character) || character == '_')))
            throw new InvalidOperationException("Invalid DM8 schema name.");
        return identifier.ToUpperInvariant();
    }

    private static void Validate(EnqueueCallbackCommand command)
    {
        if (command == null)
            throw new ArgumentNullException(nameof(command));
        if (string.IsNullOrWhiteSpace(command.EventId)
            || string.IsNullOrWhiteSpace(command.IdempotencyKey)
            || string.IsNullOrWhiteSpace(command.BusinessId)
            || string.IsNullOrWhiteSpace(command.ProcessInstanceId)
            || string.IsNullOrWhiteSpace(command.CallbackActivityId)
            || string.IsNullOrWhiteSpace(command.CallbackType))
            throw new ArgumentException("Callback command contains empty identity fields.");
    }

    private static string Truncate(string value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength
            ? value
            : value[..maxLength];
}
