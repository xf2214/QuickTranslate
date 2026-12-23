using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure;
using QuickTranslate.Infrastructure.Translation;
using QuickTranslate.Infrastructure.Cache;
using Xunit;

namespace QuickTranslate.Tests.Translation;

public class CustomOpenAiProviderTests
{
    private static AppSettings ConfiguredSettings(string baseUrl = "https://mock.test.local/v1", string model = "gpt-test")
    {
        var settings = new AppSettings { CustomLlmBaseUrl = baseUrl, CustomLlmModel = model };
        settings.SetResolvedApiKey("sk-test", ChatCompletionsEndpoint.Normalize(baseUrl));
        return settings;
    }

    private static CustomOpenAiTranslationProvider CreateProvider(
        AppSettings settings,
        DelegatingHandler? handler = null,
        TimeSpan? timeout = null)
    {
        var http = handler != null ? new HttpClient(handler) : new HttpClient();
        return new CustomOpenAiTranslationProvider(
            http, Options.Create(settings),
            NullLogger<CustomOpenAiTranslationProvider>.Instance, timeout);
    }

    private static TranslationRequest MakeRequest(string text = "Hello") =>
        new(text, null, "auto", "zh", TranslationMode.Block, Guid.NewGuid(), TranslationQuality.Balanced);

    private class LambdaHandler : DelegatingHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _func;
        public LambdaHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> func) { _func = func; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _func(request, cancellationToken);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData("https://api.openai.com.example.org/v1", false)]
    public async Task ChangingTextAndOperationOnlyChangesLastMessage(string url, bool official)
    {
        var bodies = new List<JsonElement>();
        using var provider = CreateProvider(ConfiguredSettings(url), new LambdaHandler(async (request, ct) =>
        {
            bodies.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""")
            };
        }));
        foreach (var text in new[] { "first", "second" })
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(text), default)) { }
            var body = bodies[^1];
            var messages = body.GetProperty("messages");
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Equal("system", messages[0].GetProperty("role").GetString());
            Assert.Equal("user", messages[1].GetProperty("role").GetString());
            Assert.Equal(text, messages[1].GetProperty("content").GetString());
            Assert.Equal(official, body.TryGetProperty("prompt_cache_key", out _));
            Assert.False(body.TryGetProperty("stream_options", out _));
        }
        Assert.Equal(bodies[0].GetRawText().Replace("\"first\"", "\"second\"", StringComparison.Ordinal), bodies[1].GetRawText());
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true, true)]
    [InlineData("https://api.openai.com/v1", false, false)]
    [InlineData("https://other.test/v1", true, false)]
    public async Task DebugUsageOnlyRequestsSupportedOptionsAndLogsCounts(string url, bool stream, bool expectOptions)
    {
        var logger = Substitute.For<ILogger<CustomOpenAiTranslationProvider>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var settings = ConfiguredSettings(url);
        settings.CustomLlmUseStreaming = stream;
        using var provider = new CustomOpenAiTranslationProvider(new HttpClient(new LambdaHandler(async (request, ct) =>
        {
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(expectOptions, body.TryGetProperty("stream_options", out var options));
            if (expectOptions) Assert.True(options.GetProperty("include_usage").GetBoolean());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"private-output"}}],"usage":{"prompt_tokens":1500,"prompt_cache_hit_tokens":1024}}""")
            };
        })), Options.Create(settings), logger);
        await foreach (var _ in provider.TranslateAsync(MakeRequest("private-source"), default)) { }
        var entry = Assert.Single(logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log"));
        var message = entry.GetArguments()[2]!.ToString()!;
        Assert.Contains("cached=1024 input=1500", message);
        Assert.DoesNotContain("private-", message);
        Assert.DoesNotContain("sk-test", message);
    }

    [Theory]
    [InlineData(true, "hit", 1200, 1024)]
    [InlineData(true, "malformed", 0, 0)]
    [InlineData(true, "missing", 0, 0)]
    [InlineData(false, "miss", 1200, 0)]
    [InlineData(false, "invalid", 0, 0)]
    [InlineData(false, "hit", 1200, 1024)]
    public async Task CacheUsageIsOptionalAndDoesNotChangeTranslation(bool stream, string kind, int total, int cached)
    {
        var counts = kind switch
        {
            "hit" => """{"prompt_tokens":1200,"prompt_tokens_details":{"cached_tokens":1024}}""",
            "miss" => """{"prompt_tokens":1200,"prompt_cache_hit_tokens":0}""",
            "invalid" => """{"prompt_tokens":1200,"prompt_cache_hit_tokens":1300}""",
            "malformed" => "{",
            _ => "null"
        };
        var body = stream
            ? """data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}""" + "\n\n" +
              (kind == "missing" ? "" : $$$"""data: {"choices":[],"usage":{{{counts}}}}""" + "\n\n") +
              "data: [DONE]\n\n"
            : $$$"""{"choices":[{"message":{"content":"ok"}}],"usage":{{{counts}}}}""";
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
        };
        var usage = new PromptCacheUsage { ExpectTrailer = stream };
        var chunks = await OpenAiChatResponseReader.ReadAsync(response, default, usage).ToListAsync();
        Assert.Equal("ok", chunks[^1].FullTranslation);
        Assert.Equal(total, usage.PromptTokens);
        Assert.Equal(cached, usage.CachedTokens);
    }

    [Fact]
    public async Task ScopedProvider_EarlyStreamExitReleasesClientAndReusesHandlerForNextRequest()
    {
        var clients = new List<HttpClient>();
        int handlerCount = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<AppSettings>>(Options.Create(ConfiguredSettings()));
        services.AddTranslationProvider();
        services.AddHttpClient(nameof(CustomOpenAiTranslationProvider))
            .ConfigureHttpClient(clients.Add)
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                handlerCount++;
                return new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream")
                }));
            });
        using var sp = services.BuildServiceProvider();
        var provider = sp.GetRequiredService<ITranslationProvider>();
        Assert.Empty(clients);

        for (var i = 0; i < 2; i++)
        {
            await using (var stream = provider.TranslateAsync(MakeRequest(), CancellationToken.None).GetAsyncEnumerator())
            {
                Assert.True(await stream.MoveNextAsync());
                Assert.Equal("hello", stream.Current.TextDelta);
            }
            Assert.Equal(i + 1, clients.Count);
            Assert.Throws<ObjectDisposedException>(() => clients[i].CancelPendingRequests());
        }
        Assert.Equal(1, handlerCount);
    }

    [Fact]
    public void BuildChatCompletionsUrl_HandlesTrailingSlash_MissingScheme()
    {
        Assert.Equal("https://api.openai.com/v1/chat/completions",
            CustomOpenAiTranslationProvider.BuildChatCompletionsUrl("https://api.openai.com/v1").ToString());
        Assert.Equal("https://api.openai.com/v1/chat/completions",
            CustomOpenAiTranslationProvider.BuildChatCompletionsUrl("https://api.openai.com/v1/").ToString());
        Assert.Equal("http://127.0.0.1:11434/v1/chat/completions",
            CustomOpenAiTranslationProvider.BuildChatCompletionsUrl("127.0.0.1:11434/v1").ToString());
    }

    [Fact]
    public async Task NotConfigured_FailsInsteadOfReturningSampleTranslation()
    {
        var provider = CreateProvider(new AppSettings());
        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
    }

    [Fact]
    public async Task MissingApiKey_FailsInsteadOfReturningSampleTranslation()
    {
        var s = ConfiguredSettings();
        s.ResolvedApiKey = null;
        var provider = CreateProvider(s);
        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
    }

    [Fact]
    public async Task UnscopedApiKey_IsNeverSent()
    {
        var settings = ConfiguredSettings();
        settings.ResolvedApiKey = "test-legacy";
        var provider = CreateProvider(settings, new LambdaHandler((_, _) =>
            throw new InvalidOperationException("The request must be rejected before sending.")));

        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
    }

    [Theory]
    [InlineData("http://192.168.1.4/v1", true)]
    [InlineData("http://[fd00::4]/v1", true)]
    [InlineData("http://192.168.1.4.example.test/v1", false)]
    [InlineData("http://203.0.113.4/v1", false)]
    public void AnonymousHttp_IsAllowedOnlyForLocalAddresses(string url, bool local)
    {
        if (local)
            Assert.Equal("http", ChatCompletionsEndpoint.ForRequest(url, authenticated: false).Scheme);
        else
            Assert.Throws<TranslationException>(() => ChatCompletionsEndpoint.ForRequest(url, authenticated: false));
    }

    [Fact]
    public async Task UnconfiguredRouter_IgnoresLegacyDemoCacheAndDoesNotWriteASuccess()
    {
        var settings = new AppSettings();
        var provider = CreateProvider(settings);
        var cache = new MemoryLruTranslationCache(10);
        var dictionary = NSubstitute.Substitute.For<ILocalDictionary>();
        var router = new DefaultTranslationRouter(cache, dictionary, provider, Options.Create(settings),
            NullLogger<DefaultTranslationRouter>.Instance);
        var activeKey = TranslationCacheKey.BuildForRequest("Hello", "zh", TranslationMode.Block, settings, provider.Name);
        var legacyKey = TranslationCacheKey.Build("auto", "zh", TranslationMode.Block, "v3:" + activeKey.Split(':', 2)[1]);
        cache.Add(legacyKey, new TranslationResult(legacyKey, "Hello", "[演示] Hello", "zh", false, false, true));

        var error = await Assert.ThrowsAsync<TranslationException>(() => router.TranslateBlockAsync("Hello", "zh"));

        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
        Assert.False(cache.TryGet(activeKey, out _));
    }

    [Fact]
    public async Task HttpEndpointWithApiKey_IsRejectedByProbeAndTranslation()
    {
        const string endpoint = "http://remote.example.test/v1";
        var settings = ConfiguredSettings(endpoint);
        var calls = 0;
        var provider = CreateProvider(settings, new LambdaHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Hello\"}}]}")
            });
        }));

        Assert.False((await provider.TestConnectionAsync(endpoint, settings.CustomLlmModel, "test-key")).Success);
        await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AnonymousLocalHttp_DoesNotAttachAStoredKey()
    {
        var settings = ConfiguredSettings("http://127.0.0.1:11434/v1");
        settings.CustomLlmRequireApiKey = false;
        var calls = 0;
        var provider = CreateProvider(settings, new LambdaHandler((request, _) =>
        {
            calls++;
            Assert.Equal("http://127.0.0.1:11434/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Hello\"}}]}")
            });
        }));

        Assert.True((await provider.TestConnectionAsync(settings.CustomLlmBaseUrl, settings.CustomLlmModel, "test-key")).Success);
        await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BoundCredential_IsNotSentAfterTheRuntimeEndpointIsChanged()
    {
        var settings = ConfiguredSettings();
        settings.CustomLlmBaseUrl = "https://other.example.test/v1";
        var provider = CreateProvider(settings, new LambdaHandler((_, _) =>
            throw new InvalidOperationException("The request must be rejected before sending.")));

        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
    }

    [Fact]
    public async Task SseStream_YieldsDeltas_AndFinal()
    {
        var sse = new StringBuilder();
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"你\"}}]}\n\n");
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"好\"}}]}\n\n");
        sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"世界\"}}]}\n\n");
        sse.Append("data: [DONE]\n\n");

        string? seenUrl = null;
        string? seenAuth = null;
        string? seenBody = null;
        var handler = new LambdaHandler((req, _) =>
        {
            seenUrl = req.RequestUri!.ToString();
            seenAuth = req.Headers.Authorization?.Parameter;
            seenBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream")
            });
        });

        var provider = CreateProvider(ConfiguredSettings(), handler);
        var deltas = new List<string>();
        string? finalFull = null;
        await foreach (var c in provider.TranslateAsync(MakeRequest("Hello"), CancellationToken.None))
        {
            if (!string.IsNullOrEmpty(c.TextDelta)) deltas.Add(c.TextDelta);
            if (c.IsFinal) finalFull = c.FullTranslation;
        }

        Assert.Equal("你好世界", string.Join("", deltas));
        Assert.Equal("你好世界", finalFull);

        // 请求形态：Bearer 鉴权、绝对 URL 以 /chat/completions 结尾、body 携带模型与消息
        Assert.Equal("https://mock.test.local/v1/chat/completions", seenUrl);
        Assert.Equal("sk-test", seenAuth);
        Assert.Contains("\"model\":\"gpt-test\"", seenBody);
        Assert.Contains("\"stream\":true", seenBody);
    }

    [Fact]
    public async Task JsonFallback_WhenNotEventStream()
    {
        var handler = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"content\":\"静态译文\"}}]}",
                Encoding.UTF8, "application/json")
        }));

        var provider = CreateProvider(ConfiguredSettings(), handler);
        var chunks = new List<TranslationChunk>();
        await foreach (var c in provider.TranslateAsync(MakeRequest(), CancellationToken.None))
        {
            chunks.Add(c);
        }

        Assert.Single(chunks);
        Assert.Equal("静态译文", chunks[0].FullTranslation);
    }

    [Fact]
    public async Task Http401_MapsToAuthFailed()
    {
        var handler = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":{\"message\":\"bad key\"}}", Encoding.UTF8, "application/json")
        }));

        var provider = CreateProvider(ConfiguredSettings(), handler);
        var action = async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        };

        var ex = await Assert.ThrowsAsync<TranslationException>(action);
        Assert.Equal(TranslationErrorCode.AuthFailed, ex.ErrorCode);
    }

    [Fact]
    public async Task SettingsChange_AppliesImmediately_NoRestart()
    {
        var settings = ConfiguredSettings();
        int calls = 0;
        var handler = new LambdaHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"x\"}}]}", Encoding.UTF8, "application/json")
            });
        });

        var provider = CreateProvider(settings, handler);
        await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        Assert.Equal(1, calls);

        settings.CustomLlmModel = "";
        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in provider.TranslateAsync(MakeRequest(), CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
        Assert.Equal(1, calls); // 未发出第二次 HTTP
    }
}
