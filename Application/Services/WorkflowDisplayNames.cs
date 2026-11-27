using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Reliability;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Application.Services;

public sealed class WorkflowDisplayNameCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions
    {
        SizeLimit = 4096
    });

    public bool TryGet(string userId, out string name)
        => _cache.TryGetValue(userId, out name!) && !string.IsNullOrWhiteSpace(name);

    public void Set(string userId, string name)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(name))
            return;

        _cache.Set(userId, name, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
        });
    }

    public void Dispose() => _cache.Dispose();
}

public sealed class WorkflowDisplayNames
{
    private readonly IWorkflowReliabilityStore _store;
    private readonly ICurrentUser _currentUser;
    private readonly bool _dm8Enabled;
    private readonly ILogger<WorkflowDisplayNames> _logger;
    private readonly WorkflowDisplayNameCache? _cache;

    public WorkflowDisplayNames(
        IWorkflowReliabilityStore store,
        ICurrentUser currentUser,
        IOptions<Dm8Options> dm8Options,
        ILogger<WorkflowDisplayNames> logger,
        WorkflowDisplayNameCache? cache = null)
    {
        _store = store;
        _currentUser = currentUser;
        _dm8Enabled = dm8Options.Value.Enabled;
        _logger = logger;
        _cache = cache;
    }

    public async Task<IReadOnlyDictionary<string, string>> ResolveAsync(IEnumerable<string?> userIds)
    {
        var ids = userIds.OfType<string>()
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_currentUser.UserId)
            && !string.IsNullOrWhiteSpace(_currentUser.UserName)
            && ids.Remove(_currentUser.UserId))
        {
            names[_currentUser.UserId] = _currentUser.UserName;
            _cache?.Set(_currentUser.UserId, _currentUser.UserName);
        }

        if (_cache != null && ids.Count > 0)
        {
            foreach (var id in ids.ToList())
            {
                if (_cache.TryGet(id, out var cachedName))
                {
                    names[id] = cachedName;
                    ids.Remove(id);
                }
            }
        }

        if (_dm8Enabled && ids.Count > 0)
        {
            try
            {
                foreach (var pair in await _store.GetKnownUserNamesAsync(ids))
                {
                    if (names.TryAdd(pair.Key, pair.Value))
                        _cache?.Set(pair.Key, pair.Value);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "人员姓名投影暂不可用");
            }
        }

        return names;
    }

    internal static string? Get(
        string? userId,
        IReadOnlyDictionary<string, string>? names,
        ProcessMetadataDocument? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;
        if (!string.IsNullOrWhiteSpace(metadata?.CreatedByName)
            && string.Equals(userId, metadata.CreatedBy, StringComparison.OrdinalIgnoreCase))
            return metadata.CreatedByName;
        return names?.GetValueOrDefault(userId);
    }

    internal static Dictionary<string, string> ForUsers(
        IEnumerable<string> userIds,
        IReadOnlyDictionary<string, string>? names,
        ProcessMetadataDocument? metadata = null)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in userIds)
        {
            var name = Get(id, names, metadata);
            if (name != null) result.TryAdd(id, name);
        }
        return result;
    }
}
