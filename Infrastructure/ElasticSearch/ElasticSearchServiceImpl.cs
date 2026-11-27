using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nest;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Infrastructure.ElasticSearch
{
    /// <summary>
    /// ElasticSearch 服务实现 — NEST 7.x
    ///
    /// 修复：ES 自动创建 mapping 时字符串字段类型为 text+keyword 子字段
    /// term 查询必须使用 "fieldName.keyword"，否则分词后匹配失败
    /// </summary>
    public class ElasticSearchServiceImpl : IElasticSearchService
    {
        private readonly IElasticClient _client;
        private readonly ElasticSearchOptions _options;
        private readonly ILogger<ElasticSearchServiceImpl> _logger;

        public ElasticSearchServiceImpl(
            IOptions<ElasticSearchOptions> options,
            ILogger<ElasticSearchServiceImpl> logger)
        {
            _options = options.Value;
            _logger = logger;

            var uri = new Uri(_options.Uri);
            var settings = new ConnectionSettings(uri)
                .DefaultIndex(_options.IndexName)
                .DefaultMappingFor<ProcessMetadataDocument>(
                    m => m.IdProperty(p => p.ProcessInstanceId));

            if (!string.IsNullOrWhiteSpace(_options.Username)
                && !string.IsNullOrWhiteSpace(_options.Password))
                settings.BasicAuthentication(_options.Username, _options.Password);

            _client = new ElasticClient(settings);
        }

        public async Task InitializeIndexesAsync()
        {
            await EnsureIndexAsync<ProcessMetadataDocument>(_options.IndexName);
            await EnsureSemanticIndexAsync();
            await EnsureIndexAsync<ProcessAuditRecord>(_options.AuditIndexName);
            var metadataMapping = await _client.MapAsync<ProcessMetadataDocument>(m => m
                .Index(_options.IndexName)
                .Properties(p => p.Text(t => t.Name(d => d.CreatedByName))));
            if (!metadataMapping.IsValid)
                throw new InvalidOperationException($"更新 ES 流程元数据姓名映射失败: {metadataMapping.DebugInformation}");

            var auditMapping = await _client.MapAsync<ProcessAuditRecord>(m => m
                .Index(_options.AuditIndexName)
                .Properties(p => p
                    .Text(t => t.Name(d => d.NodeName))
                    .Text(t => t.Name(d => d.OperatorName))));
            if (!auditMapping.IsValid)
                throw new InvalidOperationException($"更新 ES 审签显示字段映射失败: {auditMapping.DebugInformation}");
        }

        /// <summary>
        /// NodeSemanticMap 的 key 是动态 taskDefinitionKey，不是检索字段。
        /// dynamic=false 会保留完整 _source，但不再为每个节点 key 创建映射，
        /// 从根源上避免触发 index.mapping.total_fields.limit（默认 1000）。
        /// </summary>
        private async Task EnsureSemanticIndexAsync()
        {
            var existsResponse = await _client.Indices.ExistsAsync(
                _options.SemanticIndexName);
            var existenceDecision = ElasticsearchIndexProbe.Decide(
                existsResponse.IsValid,
                existsResponse.Exists,
                existsResponse.ApiCall?.HttpStatusCode);
            if (existenceDecision == ElasticsearchIndexDecision.Fail)
            {
                throw new Exception(
                    $"检查 ES 语义索引失败: {existsResponse.DebugInformation}");
            }

            if (existenceDecision == ElasticsearchIndexDecision.Create)
            {
                var createResponse = await _client.Indices.CreateAsync(
                    _options.SemanticIndexName,
                    c => c.Map<ProcessDefinitionSemanticDocument>(m => m
                        .AutoMap()
                        .Properties(p => p
                            .Object<Dictionary<string, NodeSemanticInfo>>(o => o
                                .Name(n => n.NodeSemanticMap)
                                .Dynamic(false)))));

                if (!createResponse.IsValid)
                {
                    throw new Exception(
                        $"创建 ES 语义索引失败: {createResponse.DebugInformation}");
                }

                _logger.LogInformation(
                    "ES 语义索引创建成功: {Index}",
                    _options.SemanticIndexName);
                return;
            }

            var mappingResponse =
                await _client.MapAsync<ProcessDefinitionSemanticDocument>(m => m
                    .Index(_options.SemanticIndexName)
                    .Properties(p => p
                        .Object<Dictionary<string, NodeSemanticInfo>>(o => o
                            .Name(n => n.NodeSemanticMap)
                            .Dynamic(false))));

            if (!mappingResponse.IsValid)
            {
                throw new Exception(
                    $"更新 ES 语义索引映射失败: {mappingResponse.DebugInformation}");
            }

            _logger.LogInformation(
                "ES 语义索引已关闭 nodeSemanticMap 动态字段映射: {Index}",
                _options.SemanticIndexName);
        }

        private async Task EnsureIndexAsync<TDocument>(string indexName)
            where TDocument : class
        {
            var existsResponse = await _client.Indices.ExistsAsync(indexName);
            var existenceDecision = ElasticsearchIndexProbe.Decide(
                existsResponse.IsValid,
                existsResponse.Exists,
                existsResponse.ApiCall?.HttpStatusCode);
            if (existenceDecision == ElasticsearchIndexDecision.Fail)
            {
                _logger.LogError(
                    "检查 ES 索引失败: Index={Index}, Error={Error}",
                    indexName,
                    existsResponse.DebugInformation);
                throw new Exception($"检查 ES 索引失败: {existsResponse.DebugInformation}");
            }

            if (existenceDecision == ElasticsearchIndexDecision.Exists)
            {
                _logger.LogInformation("ES 索引已存在: {Index}", indexName);
                return;
            }

            var createResponse = await _client.Indices.CreateAsync(
                indexName,
                c => c.Map<TDocument>(m => m.AutoMap()));

            if (!createResponse.IsValid)
            {
                _logger.LogError(
                    "创建 ES 索引失败: Index={Index}, Error={Error}",
                    indexName,
                    createResponse.DebugInformation);
                throw new Exception($"创建 ES 索引失败: {createResponse.DebugInformation}");
            }

            _logger.LogInformation("ES 索引创建成功: {Index}", indexName);
        }

        // ═══════════════════════════════════════════════════════════
        // 流程元数据
        // ═══════════════════════════════════════════════════════════

        public async Task IndexProcessMetadataAsync(ProcessMetadataDocument document)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (string.IsNullOrWhiteSpace(document.ProcessInstanceId))
                throw new ArgumentException("ProcessInstanceId 不能为空");

            var response = await _client.IndexAsync(document, idx => idx
                .Index(_options.IndexName)
                .Id(document.ProcessInstanceId));

            if (!response.IsValid)
            {
                _logger.LogError("索引流程元数据失败: {Error}", response.DebugInformation);
                throw new Exception($"索引流程元数据失败: {response.DebugInformation}");
            }

            _logger.LogInformation(
                "流程元数据写入成功: ProcessInstanceId={ProcessInstanceId}",
                document.ProcessInstanceId);
        }

        public async Task<ProcessMetadataDocument> GetProcessMetadataAsync(
            string processInstanceId)
        {
            var response = await _client.GetAsync<ProcessMetadataDocument>(
                processInstanceId, g => g.Index(_options.IndexName));

            if (!response.IsValid)
                throw new InvalidOperationException(
                    $"ES metadata query failed: {response.DebugInformation}");
            if (!response.Found) return null;
            return response.Source;
        }

        public async Task<Dictionary<string, ProcessMetadataDocument>> GetProcessMetadataBatchAsync(
    List<string> processInstanceIds)
        {
            if (processInstanceIds == null || !processInstanceIds.Any())
                return new Dictionary<string, ProcessMetadataDocument>();

            var response = await _client.MultiGetAsync(m => m
                .Index(_options.IndexName)
                .GetMany<ProcessMetadataDocument>(processInstanceIds));

            var result = new Dictionary<string, ProcessMetadataDocument>();
            if (!response.IsValid)
                throw new InvalidOperationException(
                    $"ES metadata batch query failed: {response.DebugInformation}");

            foreach (var hit in response.Hits)
            {
                if (hit.Found && hit.Source is ProcessMetadataDocument doc)
                {
                    result[hit.Id] = doc;
                }
            }

            return result;
        }

        /// <summary>
        /// 按业务 ID 查询运行中的流程
        /// 修复：使用 .keyword 子字段，避免 text 字段 term 查询因分词失败
        /// </summary>
        public async Task<ProcessMetadataDocument> GetProcessMetadataByBusinessIdAsync(
            string businessId)
        {
            if (string.IsNullOrWhiteSpace(businessId))
                throw new ArgumentException("BusinessId 不能为空");

            var response = await _client.SearchAsync<ProcessMetadataDocument>(s => s
                .Index(_options.IndexName)
                .Query(q => q
                    .Bool(b => b
                        .Must(
                            m => m.Term(t => t.Field("businessId.keyword").Value(businessId)),
                            m => m.Term(t => t.Field("status.keyword").Value("running"))
                        )
                    )
                )
                .Size(1));

            if (!response.IsValid)
                throw new InvalidOperationException(
                    $"ES metadata business query failed: {response.DebugInformation}");
            if (!response.Documents.Any())
            {
                _logger.LogWarning(
                    "未找到运行中的流程: BusinessId={BusinessId}", businessId);
                return null;
            }

            return response.Documents.First();
        }

        public async Task UpdateProcessStatusAsync(
            string processInstanceId,
            string status,
            DateTime? completedTime = null)
        {
            if (string.IsNullOrWhiteSpace(processInstanceId))
                throw new ArgumentException("ProcessInstanceId 不能为空");
            if (string.IsNullOrWhiteSpace(status))
                throw new ArgumentException("Status 不能为空");

            var scriptParams = new Dictionary<string, object> { ["status"] = status };
            if (completedTime.HasValue)
                scriptParams["completedTime"] = completedTime.Value;

            var response = await _client.UpdateAsync<ProcessMetadataDocument>(
                processInstanceId, u => u
                    .Index(_options.IndexName)
                    .Script(s => s
                        .Source("ctx._source.status = params.status; " +
                                "if (params.containsKey('completedTime')) " +
                                "{ ctx._source.completedTime = params.completedTime; }")
                        .Params(scriptParams)));

            if (!response.IsValid)
            {
                _logger.LogError(
                    "更新流程状态失败: {ProcessInstanceId}, {Error}",
                    processInstanceId, response.DebugInformation);
                throw new Exception($"更新流程状态失败: {response.DebugInformation}");
            }

            _logger.LogInformation(
                "流程状态更新成功: ProcessInstanceId={ProcessInstanceId}, Status={Status}",
                processInstanceId, status);
        }

        public async Task DeleteProcessMetadataAsync(string processInstanceId)
        {
            await _client.DeleteAsync<ProcessMetadataDocument>(
                processInstanceId, d => d.Index(_options.IndexName));
        }

        // ═══════════════════════════════════════════════════════════
        // 节点语义（流程定义级别）
        // ═══════════════════════════════════════════════════════════

        public async Task SaveNodeSemanticMapAsync(
            string processDefinitionKey,
            Dictionary<string, NodeSemanticInfo> nodeSemanticMap)
        {
            var doc = new ProcessDefinitionSemanticDocument
            {
                Id = processDefinitionKey,
                ProcessDefinitionKey = processDefinitionKey,
                NodeSemanticMap = nodeSemanticMap,
                LastUpdatedTime = DateTime.UtcNow
            };

            var response = await _client.IndexAsync(doc, idx => idx
                .Index(_options.SemanticIndexName)
                .Id(processDefinitionKey));

            if (!response.IsValid)
            {
                _logger.LogError(
                    "写入节点语义失败: {Key}, {Error}",
                    processDefinitionKey, response.DebugInformation);
                throw new Exception($"写入节点语义失败: {response.DebugInformation}");
            }

            _logger.LogInformation(
                "节点语义写入成功: {Key}, 节点数={Count}",
                processDefinitionKey, nodeSemanticMap.Count);
        }

        public async Task<Dictionary<string, NodeSemanticInfo>> GetNodeSemanticMapAsync(
            string processDefinitionKey)
        {
            var response = await _client.GetAsync<ProcessDefinitionSemanticDocument>(
                processDefinitionKey,
                g => g.Index(_options.SemanticIndexName));

            // 历史 Flowable 定义未必登记过节点语义；ES 文档不存在也会使 NEST IsValid=false。
            // 仅接受标准的文档未找到，索引缺失、鉴权和连接错误仍需暴露。
            if (response.ApiCall?.HttpStatusCode == 404 && !response.Found && response.ServerError == null
                && response.Id == processDefinitionKey && !string.IsNullOrWhiteSpace(response.Index))
            {
                _logger.LogWarning("未找到节点语义配置: {Key}", processDefinitionKey);
                return new Dictionary<string, NodeSemanticInfo>();
            }
            if (!response.IsValid)
                throw new InvalidOperationException(
                    $"ES semantic query failed: {response.DebugInformation}");
            if (!response.Found)
            {
                _logger.LogWarning("未找到节点语义配置: {Key}", processDefinitionKey);
                return new Dictionary<string, NodeSemanticInfo>();
            }

            return response.Source.NodeSemanticMap
                   ?? new Dictionary<string, NodeSemanticInfo>();
        }

        // ═══════════════════════════════════════════════════════════
        // 审计记录
        // ═══════════════════════════════════════════════════════════

        public async Task IndexAuditRecordAsync(ProcessAuditRecord record)
        {
            var response = await _client.IndexAsync(record, idx => idx
                .Index(_options.AuditIndexName)
                .Id(record.Id));

            if (!response.IsValid)
            {
                _logger.LogError(
                    "写入审计记录失败: {TaskId}, {Error}",
                    record.TaskId, response.DebugInformation);
                throw new Exception($"写入审计记录失败: {response.DebugInformation}");
            }
        }

        public async Task<List<ProcessAuditRecord>> QueryAuditRecordsByBusinessIdAsync(
            string businessId, string? processInstanceId = null)
        {
            var records = new List<ProcessAuditRecord>();
            object[]? after = null;
            while (true)
            {
                var response = await _client.SearchAsync<ProcessAuditRecord>(s => s
                    .Index(_options.AuditIndexName)
                    .Query(q => q.Bool(b => b.Filter(
                        f => f.Term(t => t.Field("businessId.keyword").Value(businessId)),
                        f => string.IsNullOrWhiteSpace(processInstanceId) ? null
                            : f.Term(t => t.Field("processInstanceId.keyword").Value(processInstanceId)))))
                    .Sort(so => so.Ascending(f => f.OperatedAt).Ascending("id.keyword"))
                    .SearchAfter(after)
                    .Size(200));
                if (!response.IsValid || response.TimedOut || response.Shards?.Failed > 0)
                    throw new InvalidOperationException($"ES audit query failed: {response.DebugInformation}");
                records.AddRange(response.Documents);
                if (response.Hits.Count < 200) return records;
                var next = response.Hits.Last().Sorts?.ToArray();
                if (next == null || next.Length != 2 || (after != null && next.SequenceEqual(after)))
                    throw new InvalidOperationException("ES audit pagination did not advance.");
                after = next;
            }
        }

        // ═══════════════════════════════════════════════════════════
        // 流程列表查询
        // ═══════════════════════════════════════════════════════════

        public async Task<(List<ProcessMetadataDocument> Items, int Total)>
            QueryProcessListAsync(ProcessListRequest request)
        {
            var from = (request.PageIndex - 1) * Math.Min(request.PageSize, 100);
            var size = Math.Min(request.PageSize, 100);

            var response = await _client.SearchAsync<ProcessMetadataDocument>(s => s
                .Index(_options.IndexName)
                .From(request.UseCursor ? 0 : from)
                .Size(size)
                .TrackTotalHits(true)
                .SearchAfter(request.UseCursor ? ProcessListCursor.Decode(request.Cursor) : null)
                .Sort(so => so.Descending(f => f.CreatedTime).Ascending("processInstanceId.keyword"))
                .Query(q => q
                    .Bool(b =>
                    {
                        var must = new List<Func<
                            QueryContainerDescriptor<ProcessMetadataDocument>,
                            QueryContainer>>();
                        if (!string.IsNullOrWhiteSpace(request.BusinessId))
                            must.Add(m => m.Term(t =>
                                t.Field("businessId.keyword").Value(request.BusinessId)));
                        if (!string.IsNullOrWhiteSpace(request.BusinessType))
                            must.Add(m => m.Term(t =>
                                t.Field("businessType.keyword").Value(request.BusinessType)));
                        if (!string.IsNullOrWhiteSpace(request.Status))
                            must.Add(m => m.Term(t =>
                                t.Field("status.keyword").Value(request.Status)));
                        if (!string.IsNullOrWhiteSpace(request.CreatedBy))
                            must.Add(m => m.Term(t =>
                                t.Field("createdBy.keyword").Value(request.CreatedBy)));
                        if (request.CreatedTimeFrom.HasValue || request.CreatedTimeTo.HasValue)
                            must.Add(m => m.DateRange(dr =>
                            {
                                dr.Field(f => f.CreatedTime);
                                if (request.CreatedTimeFrom.HasValue)
                                    dr.GreaterThanOrEquals(request.CreatedTimeFrom.Value);
                                if (request.CreatedTimeTo.HasValue)
                                    dr.LessThanOrEquals(request.CreatedTimeTo.Value);
                                return dr;
                            }));

                        if (must.Any()) b.Must(must.ToArray());
                        return b;
                    })
                )
            );

            if (!response.IsValid)
            {
                _logger.LogError("查询流程列表失败: {Error}", response.DebugInformation);
                throw new InvalidOperationException(
                    $"ES process list query failed: {response.DebugInformation}");
            }

            return (response.Documents.ToList(), (int)response.Total);
        }
    }
}
