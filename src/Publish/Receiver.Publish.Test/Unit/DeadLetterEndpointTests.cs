using System.Net;
using System.Net.Http.Json;
using Arbeidstilsynet.Receiver.DependencyInjection;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;

namespace Arbeidstilsynet.Receiver.Test;

public class DeadLetterEndpointTests
{
    [Theory]
    [InlineData("/dead-letters", null)]
    [InlineData("/dead-letters", "?ids=1-0")]
    [InlineData("/dead-letters", "?ids=1-0&ids=2-0")]
    [InlineData("/custom-dead-letters", "?ids=1-0&ids=2-0")]
    public async Task RedriveEndpoint_BindsOptionalIdsAndReturnsResult(
        string pattern,
        string? query
    )
    {
        var redriver = Substitute.For<IMeldingerRedriver>();
        var expected = new RedriveResult
        {
            SuccessfulCount = 1,
            UnsuccessfulCount = 0,
            Failures = [],
        };
        redriver.RedriveDeadLetters().Returns(expected);
        redriver.RedriveDeadLetters(Arg.Any<IReadOnlyCollection<string>>()).Returns(expected);
        await using var app = await StartApp(redriver, pattern);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.PostAsync($"{pattern}/redrive{query}", null, ct);

        response.EnsureSuccessStatusCode();
        (await response.Content.ReadFromJsonAsync<RedriveResult>(ct)).ShouldBeEquivalentTo(
            expected
        );
        if (query is null)
        {
            await redriver.Received(1).RedriveDeadLetters();
            await redriver
                .DidNotReceive()
                .RedriveDeadLetters(Arg.Any<IReadOnlyCollection<string>>());
        }
        else
        {
            string[] ids = query.Contains('&') ? ["1-0", "2-0"] : ["1-0"];
            await redriver
                .Received(1)
                .RedriveDeadLetters(
                    Arg.Is<IReadOnlyCollection<string>>(values => values.SequenceEqual(ids))
                );
            await redriver.DidNotReceive().RedriveDeadLetters();
        }

        var description = app
            .Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(group => group.Items)
            .Single(api => api.RelativePath == $"{pattern.TrimStart('/')}/redrive");
        var parameter = description.ParameterDescriptions.ShouldHaveSingleItem();
        parameter.Name.ShouldBe("ids");
        parameter.Type.ShouldBe(typeof(string[]));
        parameter.IsRequired.ShouldBeFalse();
        parameter.Source.Id.ShouldBe("Query");
    }

    [Fact]
    public async Task DeleteEndpoint_WithIds_DeletesThem()
    {
        var redriver = Substitute.For<IMeldingerRedriver>();
        redriver.DeleteDeadLetters(Arg.Any<IReadOnlyCollection<string>>()).Returns(2);
        await using var app = await StartApp(redriver, "/dead-letters");
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.DeleteAsync("/dead-letters?ids=1-0&ids=2-0", ct);

        response.EnsureSuccessStatusCode();
        (await response.Content.ReadFromJsonAsync<long>(ct)).ShouldBe(2);
        await redriver
            .Received(1)
            .DeleteDeadLetters(
                Arg.Is<IReadOnlyCollection<string>>(values =>
                    values.SequenceEqual(new[] { "1-0", "2-0" })
                )
            );
    }

    [Fact]
    public async Task DeleteEndpoint_WithoutIds_ReturnsBadRequestAndDeletesNothing()
    {
        var redriver = Substitute.For<IMeldingerRedriver>();
        await using var app = await StartApp(redriver, "/dead-letters");
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.DeleteAsync(
            "/dead-letters",
            TestContext.Current.CancellationToken
        );

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await redriver.DidNotReceive().GetDeadLetters();
        await redriver.DidNotReceive().DeleteDeadLetters(Arg.Any<IReadOnlyCollection<string>>());
    }

    private static async Task<WebApplication> StartApp(IMeldingerRedriver redriver, string pattern)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(redriver);
        builder.Services.AddEndpointsApiExplorer();
        var app = builder.Build();
        app.MapDeadLetterEndpoints(pattern);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
