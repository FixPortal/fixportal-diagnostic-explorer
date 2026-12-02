using System.Net;
using AwesomeAssertions;
using Diagnostic.Service;
using Diagnostic.Service.Common;
using Diagnostic.Service.Hubs;
using MessagePack;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static DiagnosticService.UnitTests.Hosting.ProgramHostedTests;

namespace DiagnosticService.UnitTests.Hosting;

/// <summary>
///     Pins the security posture composed in <c>Program.cs</c>: CORS, the Origin allowlist, the
///     browser cookie route and the production hardening options. Every case drives the real
///     pipeline through <see cref="WebApplicationFactory{TEntryPoint}" />.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class ProgramHardeningTests
{
    private const string NegotiatePath = "/web-hub/negotiate?negotiateVersion=1";
    private const string Preflight = "OPTIONS";

    // ---- G5: CORS and AuthMode ----

    [Fact]
    public async Task ConfiguredCorsAllowlist_EchoesAnAllowedOriginWithCredentials()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = CreatePreflight(TestOrigin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response
            .Headers.GetValues("Access-Control-Allow-Origin")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(TestOrigin);
        response
            .Headers.GetValues("Access-Control-Allow-Credentials")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("true");
    }

    [Fact]
    public async Task ConfiguredCorsAllowlist_OmitsCorsHeadersForAnotherOrigin()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = CreatePreflight("http://evil.example");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    [Fact]
    public async Task EmptyCorsAllowlistInNoneMode_ReflectsAnyOriginWithCredentials()
    {
        const string origin = "http://anywhere.example";
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var request = CreatePreflight(origin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be(origin);
        response
            .Headers.GetValues("Access-Control-Allow-Credentials")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("true");
    }

    [Theory]
    [InlineData("/web-hub")]
    [InlineData("/diagnostics")]
    public async Task NoneMode_AcceptsAnAnonymousHubConnection(string hubPath)
    {
        using var factory = CreateFactory();
        await using var connection = CreateConnection(factory, hubPath, null);

        await connection.StartAsync(TestContext.Current.CancellationToken);

        connection.State.Should().Be(HubConnectionState.Connected);
    }

    [Fact]
    public void UnparseableAuthMode_FailsAtStartupInsteadOfDefaultingToNone()
    {
        using var factory = CreateFactory(
            new Dictionary<string, string?> { ["DiagServiceSettings:Security:AuthMode"] = "Bogus" }
        );

        Action act = () => _ = factory.Server.BaseAddress;

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ApiKeyModeWithOnlyWhitespaceKeys_FailsAtStartup()
    {
        using var factory = CreateFactory(
            new Dictionary<string, string?>
            {
                ["DiagServiceSettings:Security:AuthMode"] = nameof(AuthMode.ApiKey),
                ["DiagServiceSettings:Security:ApiKeys:0"] = "   ",
                ["DiagServiceSettings:Security:AllowedCorsOrigins:0"] = TestOrigin,
            }
        );

        Action act = () => _ = factory.Server.BaseAddress;

        act.Should().Throw<InvalidOperationException>().WithMessage("*no non-empty ApiKeys are configured*");
    }

    // ---- A4: Origin allowlist ----

    [Theory]
    [InlineData("/web-hub/negotiate")]
    [InlineData("/diagnostics/negotiate")]
    [InlineData("/diagnostics")]
    public async Task DisallowedOrigin_IsForbiddenOnEveryHubPath(string path)
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = CreateKeyedRequest(HttpMethod.Post, path, "http://evil.example");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("http://localhost:2803/", "http://localhost:2803")]
    [InlineData("HTTP://LOCALHOST:2803", "http://localhost:2803")]
    [InlineData("  http://localhost:2803  ", "http://localhost:2803")]
    public async Task AllowlistEntryInADifferentForm_StillAdmitsTheNormalisedOrigin(string configured, string sent)
    {
        using var factory = CreateFactory(
            new Dictionary<string, string?>
            {
                ["DiagServiceSettings:Security:AuthMode"] = nameof(AuthMode.ApiKey),
                ["DiagServiceSettings:Security:ApiKeys:0"] = TestApiKey,
                ["DiagServiceSettings:Security:AllowedCorsOrigins:0"] = configured,
            }
        );
        using var client = factory.CreateClient();
        using var request = CreateKeyedRequest(HttpMethod.Post, NegotiatePath, sent);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AllowedOrigin_CompletesTheNegotiateHandshake()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = CreateKeyedRequest(HttpMethod.Post, NegotiatePath, TestOrigin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OriginCheck_MatchesWholePathSegmentsOnly()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        // /web-hubx is not a hub path: the Origin gate must not claim it, so the 403 can only
        // come from a prefix match.
        using var request = CreateKeyedRequest(HttpMethod.Get, "/web-hubx", "http://evil.example");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
    }

    // ---- A2: browser cookie route ----

    [Fact]
    public async Task CookieOnlyCredential_AdmitsTheBrowser()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, NegotiatePath);
        request.Headers.Add("Cookie", $"Diag-Hub-Auth={TestApiKey}");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CookieCredential_IsPercentDecodedBeforeComparison()
    {
        const string awkwardKey = "k&y=1 +/z";
        using var factory = CreateFactory(
            new Dictionary<string, string?>
            {
                ["DiagServiceSettings:Security:AuthMode"] = nameof(AuthMode.ApiKey),
                ["DiagServiceSettings:Security:ApiKeys:0"] = awkwardKey,
                ["DiagServiceSettings:Security:AllowedCorsOrigins:0"] = TestOrigin,
            }
        );
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, NegotiatePath);
        // The SPA writes encodeURIComponent(apiKey).
        request.Headers.Add("Cookie", $"Diag-Hub-Auth={Uri.EscapeDataString(awkwardKey)}");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WrongCookieWithAValidHeader_IsRejected_BecauseTheCookieIsCheckedFirst()
    {
        using var factory = CreateAuthenticatedFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, NegotiatePath);
        request.Headers.Add("Cookie", "Diag-Hub-Auth=wrong-cookie-key");
        request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, TestApiKey);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- B14: hardening options and the production error handler ----

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public void WebHubDetailedErrors_AreEnabledOnlyInDevelopment(string environment, bool expected)
    {
        using var owner = CreateFactory();
        using var factory = owner.WithWebHostBuilder(builder => builder.UseEnvironment(environment));

        factory
            .Services.GetRequiredService<IOptions<HubOptions<WebHub>>>()
            .Value.EnableDetailedErrors.Should()
            .Be(expected);
    }

    [Fact]
    public void DiagnosticHubDetailedErrors_AreNeverEnabledOutsideDevelopment()
    {
        using var owner = CreateFactory();
        using var factory = owner.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));

        factory
            .Services.GetRequiredService<IOptions<HubOptions<DiagnosticHub>>>()
            .Value.EnableDetailedErrors.Should()
            .NotBe(true);
    }

    [Fact]
    public void HubOptions_CapMessageSizeAndParallelismOnBothHubs()
    {
        using var owner = CreateFactory();
        using var factory = owner.WithWebHostBuilder(builder => builder.UseEnvironment("Production"));

        HubOptions webHub = factory.Services.GetRequiredService<IOptions<HubOptions<WebHub>>>().Value;
        HubOptions diagnosticHub = factory.Services.GetRequiredService<IOptions<HubOptions<DiagnosticHub>>>().Value;

        foreach (HubOptions options in new[] { webHub, diagnosticHub })
        {
            options.MaximumReceiveMessageSize.Should().Be(10 * 1024 * 1024);
            options.MaximumParallelInvocationsPerClient.Should().Be(5);
        }
    }

    [Fact]
    public void MessagePackProtocol_TreatsAgentPayloadsAsUntrusted()
    {
        using var factory = CreateFactory();

        var options = factory.Services.GetRequiredService<IOptions<MessagePackHubProtocolOptions>>().Value;

        options.SerializerOptions.Security.Should().BeSameAs(MessagePackSecurity.UntrustedData);
    }

    [Fact]
    public async Task ProductionPipelineFault_ReturnsAGenericBodyWithoutTheExceptionText()
    {
        using var owner = CreateAuthenticatedFactory();
        using var factory = Faulting(owner, "Production");
        using var client = factory.CreateClient();
        using var request = CreateKeyedRequest(HttpMethod.Post, NegotiatePath, TestOrigin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Be("An unexpected error occurred.");
    }

    [Fact]
    public async Task DevelopmentPipelineFault_ExposesTheExceptionText()
    {
        using var owner = CreateAuthenticatedFactory();
        using var factory = Faulting(owner, "Development");
        using var client = factory.CreateClient();
        using var request = CreateKeyedRequest(HttpMethod.Post, NegotiatePath, TestOrigin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Contain(FaultingHandlerMessage);
    }

    private const string FaultingHandlerMessage = "deliberate authentication fault";

    /// <summary>
    ///     Makes the authentication middleware throw, which is the only way to reach the exception
    ///     handler through the real pipeline: hub faults are caught inside SignalR. The caller keeps
    ///     and disposes <paramref name="owner" />, whose process environment variables outlive the derived factory.
    /// </summary>
    private static WebApplicationFactory<Program> Faulting(WebApplicationFactory<Program> owner, string environment)
    {
        return owner.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureServices(services =>
                services.AddTransient<ApiKeyAuthenticationHandler>(_ =>
                    throw new InvalidOperationException(FaultingHandlerMessage)
                )
            );
        });
    }

    private static HttpRequestMessage CreatePreflight(string origin)
    {
        var request = new HttpRequestMessage(new HttpMethod(Preflight), "/web-hub/negotiate");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        return request;
    }

    private static HttpRequestMessage CreateKeyedRequest(HttpMethod method, string path, string origin)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, TestApiKey);
        request.Headers.Add("Origin", origin);
        return request;
    }
}
