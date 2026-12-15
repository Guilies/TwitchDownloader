using System.Net;
using TwitchDownloaderCore.Tools;
using TwitchDownloaderCore.TwitchObjects.Gql;

namespace TwitchDownloaderCore.Tests.CombinedRenderTests
{
    public sealed class TwitchGqlClientTests
    {
        private const string ValidVideo = "{\"data\":{\"video\":{\"title\":\"Known good VOD\"}}}";

        [Theory]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("{\"data\":null}")]
        [InlineData("{\"data\":{}}")]
        [InlineData("{\"data\":{\"video\":null}}")]
        [InlineData("{\"errors\":[{\"message\":\"internal server error\"}]}")]
        [InlineData("not json")]
        public async Task RetriesIncompleteAndTransientResponses(string firstResponse)
        {
            int calls = 0;
            using var client = Client((_, _) => Task.FromResult(Response(++calls == 1 ? firstResponse : ValidVideo)));
            var result = await GetVideo(client);
            Assert.Equal("Known good VOD", result.data.video.title);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task PersistentIncompleteResponseFailsWithContextAfterBoundedRetries()
        {
            int calls = 0;
            using var client = Client((_, _) =>
            {
                calls++;
                return Task.FromResult(Response("{\"data\":{}}"));
            });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GetVideo(client));
            Assert.Contains("VOD 2923691306", error.Message);
            Assert.Contains("3 attempts", error.Message);
            Assert.Equal(3, calls);
        }

        [Theory]
        [InlineData("PersistedQueryNotFound")]
        [InlineData("Unauthorized")]
        [InlineData("Cannot query field on type Video")]
        public async Task PreservesPermanentGraphQlErrorsWithoutRetrying(string message)
        {
            int calls = 0;
            using var client = Client((_, _) =>
            {
                calls++;
                return Task.FromResult(Response("{\"errors\":[{\"message\":\"" + message + "\"}]}"));
            });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GetVideo(client));
            Assert.Contains(message, error.Message);
            Assert.Equal(1, calls);
        }

        [Theory]
        [InlineData(HttpStatusCode.TooManyRequests)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.RequestTimeout)]
        public async Task RetriesTransientHttpFailures(HttpStatusCode status)
        {
            int calls = 0;
            using var client = Client((_, _) => Task.FromResult(++calls == 1
                ? new HttpResponseMessage(status) : Response(ValidVideo)));
            await GetVideo(client);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task HttpTimeoutIsRetriedWithoutCancellingTheCaller()
        {
            int calls = 0;
            using var client = Client((_, _) => ++calls == 1
                ? Task.FromException<HttpResponseMessage>(new TaskCanceledException("request timeout"))
                : Task.FromResult(Response(ValidVideo)));
            await GetVideo(client);
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task CallerCancellationIsPropagatedWithoutRetrying()
        {
            int calls = 0;
            using var cancellation = new CancellationTokenSource();
            using var client = Client(async (_, token) =>
            {
                calls++;
                cancellation.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return Response(ValidVideo);
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetVideo(client, cancellation.Token));
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task CancellationDuringBackoffStopsFurtherRequests()
        {
            using var cancellation = new CancellationTokenSource();
            int calls = 0;
            using var client = Client((_, _) =>
            {
                calls++;
                return Task.FromResult(Response("{}"));
            });
            var task = GetVideo(client, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(1, calls);
        }

        private static Task<GqlVideoResponse> GetVideo(HttpClient client, CancellationToken token = default) =>
            TwitchGqlClient.SendAsync<GqlVideoResponse>(client,
                () => new HttpRequestMessage(HttpMethod.Post, "https://gql.twitch.tv/gql")
                {
                    Content = new StringContent("{}")
                }, "metadata for VOD 2923691306", result => result?.data?.video != null, token);

        internal static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };

        internal static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            new(new Handler(handler)) { BaseAddress = new Uri("https://gql.twitch.tv/gql") };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
            public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => _handler(request, token);
        }
    }
}
