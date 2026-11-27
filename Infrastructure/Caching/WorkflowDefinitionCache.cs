using System.Collections.Concurrent;
using System.Xml.Linq;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using Microsoft.Extensions.Caching.Memory;

namespace FlowableWrapper.Infrastructure.Caching;

public sealed record CachedBpmnDefinition(
    string Xml,
    XDocument Document,
    IReadOnlyDictionary<string, NodeSemanticInfo> NodeMap);

/// <summary>
/// 不可变流程定义缓存：
/// 仅缓存已发布且带版本/精确 ID（key:version:uuid）的 BPMN XML、解析树与配置。
/// 禁止缓存 latest 查询或空结果（null），以保证新版发布立即生效。
/// </summary>
public sealed class WorkflowDefinitionCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions
    {
        SizeLimit = 512
    });

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<CachedBpmnDefinition> GetOrLoadBpmnAsync(
        string processDefinitionId,
        Func<Task<string>> xmlLoader)
    {
        if (string.IsNullOrWhiteSpace(processDefinitionId))
            throw new ArgumentException("processDefinitionId is required.", nameof(processDefinitionId));

        var cacheKey = "bpmn:" + processDefinitionId;
        if (_cache.TryGetValue<CachedBpmnDefinition>(cacheKey, out var cached) && cached != null)
            return cached;

        var gate = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue<CachedBpmnDefinition>(cacheKey, out cached) && cached != null)
                return cached;

            var xml = await xmlLoader();
            if (string.IsNullOrWhiteSpace(xml))
                throw new InvalidOperationException($"Flowable BPMN resource missing: {processDefinitionId}.");

            var document = WorkflowArtifactCompiler.Parse(xml);
            var nodeMap = WorkflowArtifactCompiler.ReadNodeMap(document);
            cached = new CachedBpmnDefinition(xml, document, nodeMap);

            _cache.Set(cacheKey, cached, new MemoryCacheEntryOptions
            {
                Size = 1,
                SlidingExpiration = TimeSpan.FromHours(6)
            });
            return cached;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<FlowableProcessDefinition?> GetOrLoadVersionedDefinitionAsync(
        string key,
        int version,
        Func<Task<FlowableProcessDefinition?>> loader)
    {
        var cacheKey = $"def:{key}:{version}";
        if (_cache.TryGetValue<FlowableProcessDefinition>(cacheKey, out var cached) && cached != null)
            return cached;

        var gate = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue<FlowableProcessDefinition>(cacheKey, out cached) && cached != null)
                return cached;

            var loaded = await loader();
            if (loaded != null && !string.IsNullOrWhiteSpace(loaded.Id))
            {
                _cache.Set(cacheKey, loaded, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    SlidingExpiration = TimeSpan.FromHours(6)
                });
            }
            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<WorkflowDefinitionConfig?> GetOrLoadDefinitionConfigAsync(
        string key,
        int version,
        Func<Task<WorkflowDefinitionConfig?>> loader)
    {
        var cacheKey = $"cfg:{key}:{version}";
        if (_cache.TryGetValue<WorkflowDefinitionConfig>(cacheKey, out var cached) && cached != null)
            return cached;

        var gate = _locks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue<WorkflowDefinitionConfig>(cacheKey, out cached) && cached != null)
                return cached;

            var loaded = await loader();
            if (loaded != null)
            {
                _cache.Set(cacheKey, loaded, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    SlidingExpiration = TimeSpan.FromHours(6)
                });
            }
            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    public static Dictionary<string, NodeSemanticInfo> CopyNodeMap(
        IReadOnlyDictionary<string, NodeSemanticInfo> source)
        => new(source, StringComparer.OrdinalIgnoreCase);

    public void Dispose()
    {
        _cache.Dispose();
    }
}
