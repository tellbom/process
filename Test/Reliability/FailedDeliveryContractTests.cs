using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Domain.Reliability;
using Xunit;

namespace FlowableWrapper.Test.Reliability;

public sealed class FailedDeliveryContractTests
{
    [Fact]
    public void Dead_letter_maps_to_neutral_contract_and_exposes_retry_and_cancel()
    {
        var callbackEvent = CreateEvent(CallbackEventStatus.DeadLetter);
        var business = new WorkflowBusinessInstance
        {
            BusinessId = callbackEvent.BusinessId,
            BusinessTitle = "质量归零",
            ProcessInstanceId = callbackEvent.ProcessInstanceId,
            FlowState = "completed"
        };

        var result = FailedDeliveryAppService.Map(
            callbackEvent,
            business,
            includeFullError: true);

        Assert.Equal(FailedDeliverySources.CallbackOutbox, result.Source);
        Assert.Equal(callbackEvent.EventId, result.DeliveryId);
        Assert.Equal("https://business.example/callback", result.Target);
        Assert.Equal("business.example", result.TargetSystem);
        Assert.Equal("completed", result.ProcessState);
        Assert.Equal(
            new[]
            {
                FailedDeliveryActions.RetryDelivery,
                FailedDeliveryActions.CancelDelivery
            },
            result.AvailableActions);
    }

    [Fact]
    public void Cancelled_delivery_has_no_available_actions()
    {
        var result = FailedDeliveryAppService.Map(
            CreateEvent(CallbackEventStatus.Cancelled),
            null,
            includeFullError: true);

        Assert.Equal(CallbackEventStatus.Cancelled, result.Status);
        Assert.Equal("not_active", result.ProcessState);
        Assert.Empty(result.AvailableActions);
        Assert.Equal("{}", result.PayloadJson);
        Assert.Null(result.RequestHeaders);
    }

    [Fact]
    public void Map_extracts_business_callback_body_and_non_empty_headers()
    {
        var bodyJson = "{\"businessId\":\"biz-1\",\"callbackType\":\"NODE_COMPLETED\"}";
        var payload = System.Text.Json.JsonSerializer.Serialize(new CallbackDispatchEnvelope
        {
            Url = "http://127.0.0.1:5012/api/test/workbench-callback",
            Headers = new Dictionary<string, string>
            {
                ["X-Tenant"] = "default"
            },
            Body = bodyJson
        });
        var callbackEvent = CreateEvent(CallbackEventStatus.Succeeded, payload);

        var result = FailedDeliveryAppService.Map(callbackEvent, null, includeFullError: false);

        Assert.Equal("http://127.0.0.1:5012/api/test/workbench-callback", result.Target);
        Assert.Equal(bodyJson, result.PayloadJson);
        Assert.NotNull(result.RequestHeaders);
        Assert.Equal("default", result.RequestHeaders!["X-Tenant"]);
    }

    [Fact]
    public void Map_falls_back_gracefully_when_payload_is_not_envelope_json()
    {
        var callbackEvent = CreateEvent(CallbackEventStatus.DeadLetter, "raw-non-json-payload");

        var result = FailedDeliveryAppService.Map(callbackEvent, null, includeFullError: false);

        Assert.Null(result.Target);
        Assert.Null(result.RequestHeaders);
        Assert.Equal("raw-non-json-payload", result.PayloadJson);
    }

    private static WorkflowCallbackEvent CreateEvent(string status, string? payload = null)
        => new()
        {
            EventId = "event-1",
            IdempotencyKey = "process-end:process-1:end:process_completed",
            BusinessId = "business-1",
            ProcessInstanceId = "process-1",
            CallbackActivityId = "process_end",
            CallbackType = "process_completed",
            Payload = payload ?? "{\"url\":\"https://business.example/callback\",\"headers\":{},\"body\":\"{}\"}",
            Status = status,
            AttemptCount = 5,
            LastHttpStatus = 500,
            LastError = "HTTP 500",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
}
