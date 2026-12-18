using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Tests.Core.Middleware;

public class GlobalExceptionFilterTests
{
    private readonly Mock<ILogger<GlobalExceptionFilter>> _mockLogger;
    private readonly Mock<IHostEnvironment> _mockEnv;

    public GlobalExceptionFilterTests()
    {
        _mockLogger = new Mock<ILogger<GlobalExceptionFilter>>();
        _mockEnv = new Mock<IHostEnvironment>();
    }

    private static ExceptionContext CreateExceptionContext(Exception exception)
    {
        var actionContext = new ActionContext(
            new DefaultHttpContext(),
            new RouteData(),
            new ActionDescriptor());

        return new ExceptionContext(actionContext, new List<IFilterMetadata>())
        {
            Exception = exception
        };
    }

    [Fact]
    public void OnException_WhenDevelopmentEnvironment_Returns500WithExceptionMessageAndMarksHandled()
    {
        // Arrange
        _mockEnv.Setup(e => e.EnvironmentName).Returns(Environments.Development);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var exception = new InvalidOperationException("Detailed database connection failure");
        var context = CreateExceptionContext(exception);

        // Act
        filter.OnException(context);

        // Assert
        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(500, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Detailed database connection failure", spokesResult.ErrorMessage);

        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Unhandled exception in API Controller.")),
                exception,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void OnException_WhenNonDevelopmentEnvironment_Returns500WithGenericMessageAndMarksHandled(string environmentName)
    {
        // Arrange
        _mockEnv.Setup(e => e.EnvironmentName).Returns(environmentName);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var exception = new InvalidOperationException("Sensitive internal database connection string");
        var context = CreateExceptionContext(exception);

        // Act
        filter.OnException(context);

        // Assert
        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(500, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("An unexpected error occurred. Please contact support.", spokesResult.ErrorMessage);

        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Unhandled exception in API Controller.")),
                exception,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void OnException_WhenDomainException_Returns400WithErrorCodeAndLogsWarning()
    {
        // Arrange
        _mockEnv.Setup(e => e.EnvironmentName).Returns(Environments.Production);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var domainEx = new DomainException("Employee not found in organization", "EMPLOYEE_NOT_FOUND");
        var context = CreateExceptionContext(domainEx);

        // Act
        filter.OnException(context);

        // Assert
        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(400, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Employee not found in organization", spokesResult.ErrorMessage);
        Assert.Equal("EMPLOYEE_NOT_FOUND", spokesResult.Code);

        // Verify warning was logged (not error)
        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Domain exception in API Controller")),
                domainEx,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public void OnException_WhenDomainExceptionWithoutErrorCode_Returns400WithNullCode()
    {
        // Arrange
        _mockEnv.Setup(e => e.EnvironmentName).Returns(Environments.Production);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var domainEx = new DomainException("Operation violates domain rules");
        var context = CreateExceptionContext(domainEx);

        // Act
        filter.OnException(context);

        // Assert
        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(400, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal("Operation violates domain rules", spokesResult.ErrorMessage);
        Assert.Null(spokesResult.Code);
    }

    [Theory]
    [InlineData(StatusCodes.Status413PayloadTooLarge, "Request body too large. The max request body size is 1000000 bytes.", "Request body too large.", "PAYLOAD_TOO_LARGE")]
    [InlineData(StatusCodes.Status400BadRequest, "Unexpected end of request content.", "Bad request.", "BAD_REQUEST")]
    [InlineData(StatusCodes.Status408RequestTimeout, "Reading the request body timed out.", "Request timed out.", "BAD_REQUEST")]
    public void OnException_WhenBadHttpRequestExceptionInProduction_ReturnsExact4xxWithSafeMessageAndLogsWarning(
        int expectedStatus,
        string rawExceptionMessage,
        string expectedProdMessage,
        string expectedCode)
    {
        _mockEnv.Setup(e => e.EnvironmentName).Returns(Environments.Production);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var badHttpEx = new BadHttpRequestException(rawExceptionMessage, expectedStatus);
        var context = CreateExceptionContext(badHttpEx);

        filter.OnException(context);

        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(expectedStatus, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal(expectedProdMessage, spokesResult.ErrorMessage);
        Assert.Equal(expectedCode, spokesResult.Code);

        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Bad HTTP request in API Controller")),
                badHttpEx,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public void OnException_WhenBadHttpRequestExceptionInDevelopment_ReturnsExact413WithDetailedMessage()
    {
        _mockEnv.Setup(e => e.EnvironmentName).Returns(Environments.Development);
        var filter = new GlobalExceptionFilter(_mockLogger.Object, _mockEnv.Object);
        var badHttpEx = new BadHttpRequestException("Request body too large. The max request body size is 1000000 bytes.", StatusCodes.Status413PayloadTooLarge);
        var context = CreateExceptionContext(badHttpEx);

        filter.OnException(context);

        Assert.True(context.ExceptionHandled);
        var objectResult = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, objectResult.StatusCode);

        var spokesResult = Assert.IsType<SpokesResult>(objectResult.Value);
        Assert.False(spokesResult.IsSuccess);
        Assert.Equal(badHttpEx.Message, spokesResult.ErrorMessage);
        Assert.Equal("PAYLOAD_TOO_LARGE", spokesResult.Code);
    }
}
