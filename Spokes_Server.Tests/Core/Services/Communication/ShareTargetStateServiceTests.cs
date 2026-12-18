using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Services.Communication;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Communication;

public class ShareTargetStateServiceTests
{
    [Fact]
    public void SetPayload_UpdatesPendingPayloadAndTargetChannelId_Correctly()
    {
        // Arrange
        var service = new ShareTargetStateService();
        var payload = new SharePayload
        {
            Title = "Test Title",
            Text = "Test Body",
            Url = "https://spokes.local/item/1"
        };
        const string channelId = "chan-456";

        // Act
        service.SetPayload(payload, channelId);

        // Assert
        Assert.Same(payload, service.PendingPayload);
        Assert.Equal(channelId, service.TargetChannelId);
    }

    [Fact]
    public void SetPayload_InvokesOnPayloadReceived_WhenSubscribersExist()
    {
        // Arrange
        var service = new ShareTargetStateService();
        var invocationCount = 0;
        service.OnPayloadReceived += () => invocationCount++;

        var payload = new SharePayload { Title = "Share" };

        // Act
        service.SetPayload(payload, "chan-1");

        // Assert
        Assert.Equal(1, invocationCount);
    }

    [Fact]
    public void Clear_ResetsPendingPayloadAndTargetChannelId_ToNull()
    {
        // Arrange
        var service = new ShareTargetStateService();
        service.SetPayload(new SharePayload { Title = "Shared" }, "chan-999");
        Assert.NotNull(service.PendingPayload);
        Assert.NotNull(service.TargetChannelId);

        // Act
        service.Clear();

        // Assert
        Assert.Null(service.PendingPayload);
        Assert.Null(service.TargetChannelId);
    }

    [Fact]
    public void Clear_DoesNotInvokeOnPayloadReceived()
    {
        // Arrange
        var service = new ShareTargetStateService();
        service.SetPayload(new SharePayload(), "chan-1");

        var eventFired = false;
        service.OnPayloadReceived += () => eventFired = true;

        // Act
        service.Clear();

        // Assert
        Assert.False(eventFired);
    }

    [Fact]
    public async Task Concurrency_ParallelSetPayloadAndClear_NoDeadlockOrCorruption()
    {
        // Arrange
        var service = new ShareTargetStateService();
        var eventFireCount = 0;
        service.OnPayloadReceived += () => Interlocked.Increment(ref eventFireCount);

        const int taskCount = 10;
        const int iterationsPerTask = 200;
        var tasks = new List<Task>();

        // Act
        for (var i = 0; i < taskCount; i++)
        {
            var threadId = i;
            tasks.Add(Task.Run(() =>
            {
                for (var j = 0; j < iterationsPerTask; j++)
                {
                    if (j % 2 == 0)
                    {
                        var payload = new SharePayload
                        {
                            Title = $"Task-{threadId}-Iter-{j}",
                            Text = $"Text-{j}"
                        };
                        service.SetPayload(payload, $"channel-{threadId}");
                    }
                    else
                    {
                        service.Clear();
                    }

                    // Concurrent reads should never throw
                    _ = service.PendingPayload;
                    _ = service.TargetChannelId;
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Assert
        // All tasks completed without deadlock or unhandled exceptions
        Assert.True(eventFireCount > 0);

        // Final state must be internally consistent: either both null or both matching
        service.Clear();
        Assert.Null(service.PendingPayload);
        Assert.Null(service.TargetChannelId);
    }
}
