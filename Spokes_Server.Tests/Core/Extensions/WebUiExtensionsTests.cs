using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using Moq;
using Spokes_Server.Core.Extensions;
using Xunit;

namespace Spokes_Server.Tests.Core.Extensions;

public class WebUiExtensionsTests
{
    [Fact]
    public async Task InvokeVoidSafeAsync_InvokesRuntimeAndSwallowsCircuitExceptions()
    {
        var jsMock = new Mock<IJSRuntime>();
        jsMock.Setup(x => x.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "spokesTest",
                It.IsAny<CancellationToken>(),
                It.IsAny<object?[]?>()))
            .Returns(new ValueTask<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(Mock.Of<Microsoft.JSInterop.Infrastructure.IJSVoidResult>()));

        await jsMock.Object.InvokeVoidSafeAsync("spokesTest", "arg1");
        jsMock.Verify(x => x.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
            "spokesTest",
            It.IsAny<CancellationToken>(),
            It.Is<object?[]?>(a => a != null && a.Length == 1 && (string?)a[0] == "arg1")), Times.Once);

        foreach (var ex in new Exception[]
        {
            new JSDisconnectedException("disconnected"),
            new TaskCanceledException("canceled"),
            new ObjectDisposedException("runtime"),
            new InvalidOperationException("not ready")
        })
        {
            var throwingMock = new Mock<IJSRuntime>();
            throwingMock.Setup(x => x.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                    "spokesTest",
                    It.IsAny<CancellationToken>(),
                    It.IsAny<object?[]?>()))
                .ThrowsAsync(ex);

            await throwingMock.Object.InvokeVoidSafeAsync("spokesTest");
        }
    }

    [Fact]
    public async Task InvokeSafeAsync_ReturnsValueOrFallbackOnCircuitExceptions()
    {
        var jsMock = new Mock<IJSRuntime>();
        jsMock.Setup(x => x.InvokeAsync<bool>(
                "spokesFlag",
                It.IsAny<CancellationToken>(),
                It.IsAny<object?[]?>()))
            .ReturnsAsync(true);

        var ok = await jsMock.Object.InvokeSafeAsync("spokesFlag", false);
        Assert.True(ok);

        var disconnectedMock = new Mock<IJSRuntime>();
        disconnectedMock.Setup(x => x.InvokeAsync<bool>(
                "spokesFlag",
                It.IsAny<CancellationToken>(),
                It.IsAny<object?[]?>()))
            .ThrowsAsync(new JSDisconnectedException("disconnected"));

        var fallback = await disconnectedMock.Object.InvokeSafeAsync("spokesFlag", true);
        Assert.True(fallback);

        var moduleMock = new Mock<IJSObjectReference>();
        moduleMock.Setup(m => m.InvokeAsync<string>(
                "getValue",
                It.IsAny<CancellationToken>(),
                It.IsAny<object?[]?>()))
            .ThrowsAsync(new TaskCanceledException("cancelled"));
        var moduleFallback = await moduleMock.Object.InvokeSafeAsync("getValue", "fallback");
        Assert.Equal("fallback", moduleFallback);
    }
}
