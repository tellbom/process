using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Infrastructure.Reliability;

public sealed class OperationConcurrencyGate
{
    private readonly SemaphoreSlim _total;
    private readonly SemaphoreSlim _processStart;
    private readonly SemaphoreSlim _taskComplete;
    private readonly SemaphoreSlim _pendingQuery;
    private readonly TimeSpan _waitTimeout;

    public OperationConcurrencyGate(IOptions<OperationConcurrencyOptions> options)
    {
        var value = options.Value;
        _total = Create(value.Total);
        _processStart = Create(value.ProcessStart);
        _taskComplete = Create(value.TaskComplete);
        _pendingQuery = Create(value.PendingQuery);
        _waitTimeout = value.WaitTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(Math.Clamp(value.WaitTimeoutSeconds, 1, 300))
            : Timeout.InfiniteTimeSpan;
    }

    public Task<IDisposable> EnterProcessStartAsync(CancellationToken cancellationToken)
        => EnterAsync(_total, _processStart, _waitTimeout, cancellationToken);

    public Task<IDisposable> EnterTaskCompleteAsync(CancellationToken cancellationToken)
        => EnterAsync(_total, _taskComplete, _waitTimeout, cancellationToken);

    public Task<IDisposable> EnterPendingQueryAsync(CancellationToken cancellationToken)
        => EnterAsync(_total, _pendingQuery, _waitTimeout, cancellationToken);

    private static SemaphoreSlim Create(int concurrency)
    {
        var bounded = Math.Clamp(concurrency, 1, 2000);
        return new SemaphoreSlim(bounded, bounded);
    }

    private static async Task<IDisposable> EnterAsync(
        SemaphoreSlim total,
        SemaphoreSlim operation,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        if (!await total.WaitAsync(waitTimeout, cancellationToken))
            throw new BusinessException("当前并发请求过多，请稍后重试。", "CONCURRENCY_LIMIT_EXCEEDED");

        var acquiredOperation = false;
        try
        {
            if (!await operation.WaitAsync(waitTimeout, cancellationToken))
                throw new BusinessException("当前并发请求过多，请稍后重试。", "CONCURRENCY_LIMIT_EXCEEDED");

            acquiredOperation = true;
            return new Lease(total, operation);
        }
        finally
        {
            if (!acquiredOperation)
                total.Release();
        }
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _total;
        private SemaphoreSlim? _operation;

        public Lease(SemaphoreSlim total, SemaphoreSlim operation)
        {
            _total = total;
            _operation = operation;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _operation, null)?.Release();
            Interlocked.Exchange(ref _total, null)?.Release();
        }
    }
}
