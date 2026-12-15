using System.Net;
using System.Text;
using Arbeidstilsynet.Receiver.DependencyInjection;
using Arbeidstilsynet.Receiver.Implementation;
using NSubstitute;
using Shouldly;

namespace Arbeidstilsynet.Receiver.Test;

public class MeldingerClientTests
{
    private readonly RecordingHandler _handler = new();
    private readonly MeldingerClient _sut;

    public MeldingerClientTests()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory
            .CreateClient(DependencyInjectionExtensions.MeldingerReceiverApiClientKey)
            .Returns(new HttpClient(_handler) { BaseAddress = new Uri("http://receiver/") });
        _sut = new MeldingerClient(factory);
    }

    [Fact]
    public async Task DeleteConsumer_SendsDeleteWithForceFlag()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.NoContent);

        await _sut.DeleteConsumer("my consumer", force: true);

        _handler.Request!.Method.ShouldBe(HttpMethod.Delete);
        _handler.Request.RequestUri!.PathAndQuery.ShouldBe(
            "/subscriptions/my%20consumer?force=true"
        );
    }

    [Fact]
    public async Task DeleteConsumer_WhenConflict_Throws()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.Conflict);

        var exception = await Should.ThrowAsync<HttpRequestException>(() =>
            _sut.DeleteConsumer("consumer")
        );
        exception.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task RenameConsumer_PostsNewNameAndReturnsManifest()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"consumerName":"new","appRegistrations":[{"appId":"app","messageSource":"Api"}]}""",
                Encoding.UTF8,
                "application/json"
            ),
        };

        var result = await _sut.RenameConsumer("old", "new");

        _handler.Request!.Method.ShouldBe(HttpMethod.Post);
        _handler.Request.RequestUri!.PathAndQuery.ShouldBe("/subscriptions/old/rename");
        _handler.RequestBody!.ShouldContain("\"NewConsumerName\":\"new\"");
        result.ConsumerName.ShouldBe("new");
        result.AppRegistrations.Single().AppId.ShouldBe("app");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpResponseMessage Response { get; set; } = new(HttpStatusCode.OK);
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Request = request;
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return Response;
        }
    }
}
