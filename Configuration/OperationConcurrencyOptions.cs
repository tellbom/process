namespace FlowableWrapper.Configuration;

public sealed class OperationConcurrencyOptions
{
    public const string SectionName = "OperationConcurrency";

    public int Total { get; set; } = 128;
    public int ProcessStart { get; set; } = 64;
    public int TaskComplete { get; set; } = 64;
    public int PendingQuery { get; set; } = 64;
    public int WaitTimeoutSeconds { get; set; } = 15;
}
