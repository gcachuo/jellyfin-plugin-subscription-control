using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyMovie.Plugin.Api;
using EasyMovie.Plugin.Configuration;
using EasyMovie.Plugin.Models;
using FluentAssertions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace EasyMovie.Plugin.Tests.Api;

public class SubscriptionClientTests
{
    private readonly Mock<IMemoryCache> _cacheMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<ILogger<SubscriptionClient>> _loggerMock;
    private readonly SubscriptionClient _client;

    public SubscriptionClientTests()
    {
        _cacheMock = new Mock<IMemoryCache>();
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _loggerMock = new Mock<ILogger<SubscriptionClient>>();
        _client = new SubscriptionClient(_cacheMock.Object, _httpClientFactoryMock.Object, _loggerMock.Object);
    }

    /// <summary>
    /// Test ID: SC-001
    /// Given: Configuration with empty API URL
    /// When: GetStatusAsync is called
    /// Then: Returns fail-safe status without calling API
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_EmptyApiUrl_ReturnsFailSafe()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration { ApiUrl = "" };

        // Act
        var result = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.FailSafe.Should().BeTrue();
        result.Status.Should().Be("active");
        result.Error.Should().Contain("API URL not configured");
    }

    /// <summary>
    /// Test ID: SC-002
    /// Given: A cached subscription status exists
    /// When: GetStatusAsync is called
    /// Then: Returns cached value without calling API
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_CachedValue_ReturnsCached()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com",
            CacheDurationMinutes = 10
        };
        var cachedStatus = new SubscriptionStatus { Status = "active", Cached = false };
        
        object? cacheValue = cachedStatus;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(true);

        // Act
        var result = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Cached.Should().BeTrue();
        result.Status.Should().Be("active");
    }

    /// <summary>
    /// Test ID: SC-003
    /// Given: Valid API configuration and successful HTTP response
    /// When: GetStatusAsync is called
    /// Then: Returns deserialized subscription status with plan info
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_ApiSuccess_ReturnsStatus()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var expectedStatus = new SubscriptionStatus
        {
            Status = "active",
            Plan = new PlanInfo
            {
                Id = "basic",
                Name = "Basic Plan",
                EnableAllFolders = false,
                AllowLiveTv = false,
                EnabledFolderIds = new[] { Guid.NewGuid().ToString() }
            }
        };

        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(JsonSerializer.Serialize(expectedStatus))
            });

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var result = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be("active");
        result.Plan.Should().NotBeNull();
        result.Plan!.Id.Should().Be("basic");
    }

    /// <summary>
    /// Test ID: SC-004
    /// Given: API returns HTTP 500 error
    /// When: GetStatusAsync is called
    /// Then: Returns fail-safe status with error message
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_ApiError_ReturnsFailSafe()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.InternalServerError
            });

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var result = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.FailSafe.Should().BeTrue();
        result.Error.Should().Contain("API status 500");
    }

    /// <summary>
    /// Test ID: SC-005
    /// Given: HTTP client throws network exception
    /// When: GetStatusAsync is called
    /// Then: Returns fail-safe status with exception message
    /// </summary>
    [Fact]
    public async Task GetStatusAsync_HttpException_ReturnsFailSafe()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Network error"));

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var result = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.FailSafe.Should().BeTrue();
        result.Error.Should().Contain("Network error");
    }

    [Fact]
    public async Task GetStatusAsync_ExpiredThenHttp500_ReturnsStaleExpiredStatus()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var callCount = 0;
        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return new HttpResponseMessage
                    {
                        StatusCode = HttpStatusCode.OK,
                        Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = "expired" }))
                    };
                }

                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.InternalServerError
                };
            });

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var initial = await _client.GetStatusAsync(user, config, CancellationToken.None);
        var fallback = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        initial.IsExpired.Should().BeTrue();
        fallback.IsExpired.Should().BeTrue();
        fallback.Cached.Should().BeTrue();
        fallback.FailSafe.Should().BeFalse();
        fallback.Error.Should().Contain("API status 500");
    }

    [Fact]
    public async Task GetStatusAsync_ExpiredThenTimeout_ReturnsStaleExpiredStatus()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var callCount = 0;
        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    return Task.FromResult(new HttpResponseMessage
                    {
                        StatusCode = HttpStatusCode.OK,
                        Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = "expired" }))
                    });
                }

                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Request timed out"));
            });

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var initial = await _client.GetStatusAsync(user, config, CancellationToken.None);
        var fallback = await _client.GetStatusAsync(user, config, CancellationToken.None);

        // Assert
        initial.IsExpired.Should().BeTrue();
        fallback.IsExpired.Should().BeTrue();
        fallback.Cached.Should().BeTrue();
        fallback.FailSafe.Should().BeFalse();
        fallback.Error.Should().Contain("timed out");
    }

    [Fact]
    public async Task GetStatusAsync_ConcurrentCallsWithColdCache_ExecutesSingleHttpRequest()
    {
        // Arrange
        var user = CreateTestUser();
        var config = new PluginConfiguration
        {
            ApiUrl = "http://test.com/api",
            ApiTimeoutSeconds = 30,
            CacheDurationMinutes = 0
        };

        var callCount = 0;
        var httpMessageHandlerMock = new Mock<HttpMessageHandler>();
        httpMessageHandlerMock
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage _, CancellationToken _) =>
            {
                Interlocked.Increment(ref callCount);
                await Task.Delay(50);
                return new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.OK,
                    Content = new StringContent(JsonSerializer.Serialize(new SubscriptionStatus { Status = "active" }))
                };
            });

        _httpClientFactoryMock
            .Setup(x => x.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(httpMessageHandlerMock.Object));

        object? cacheValue = null;
        _cacheMock
            .Setup(x => x.TryGetValue(It.IsAny<object>(), out cacheValue))
            .Returns(false);

        // Act
        var tasks = new Task<SubscriptionStatus>[10];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = _client.GetStatusAsync(user, config, CancellationToken.None);
        }

        var results = await Task.WhenAll(tasks);

        // Assert
        callCount.Should().Be(1);
        results.Should().HaveCount(10);
        results.Should().OnlyContain(r => r.Status == "active" && !r.FailSafe);
    }

    private static User CreateTestUser()
    {
        return new User("testuser", "Test", "User");
    }
}
