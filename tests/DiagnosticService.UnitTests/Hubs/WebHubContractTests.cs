using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Diagnostic.Service.Hubs;
using Xunit;

namespace DiagnosticService.UnitTests.Hubs;

/// <summary>
///     The SPA and the service agree on hub method names purely by string literal: the Angular
///     client invokes and subscribes by name, and SignalR dispatches by name. A server-side rename
///     compiles clean on both sides and only fails at runtime. These reflection tests pin the
///     server-side names against <c>contracts/web-hub-contract.json</c>, the one artefact the SPA's
///     own spec (<c>diagnostics-web/src/app/services/hub-contract.spec.ts</c>) reads too, so a
///     rename has to change the artefact and is then caught by whichever side did not follow. (DE-24, F1)
/// </summary>
public sealed class WebHubContractTests
{
    private static readonly JsonElement Contract = LoadContract();

    /// <summary>
    ///     Every public RPC method on WebHub must be in the contract and vice versa. The
    ///     OnConnected/OnDisconnected lifecycle overrides are excluded: they are not SPA-callable.
    /// </summary>
    [Fact]
    public void WebHub_RpcMethodNames_MatchTheSharedContract()
    {
        string[] hubMethods = typeof(WebHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name is not (nameof(WebHub.OnConnectedAsync) or nameof(WebHub.OnDisconnectedAsync)))
            .Select(m => m.Name)
            .Order()
            .ToArray();

        hubMethods
            .Should()
            .Equal(
                Names("serverMethods"),
                "a WebHub rename must be made in contracts/web-hub-contract.json too (DE-24)"
            );
    }

    /// <summary>
    ///     The IWebHubClient callback interface is what the server pushes on; each method name must
    ///     be in the contract's callback list, and vice versa.
    /// </summary>
    [Fact]
    public void WebHubClient_CallbackNames_MatchTheSharedContract()
    {
        string[] callbackNames = typeof(IWebHubClient).GetMethods().Select(m => m.Name).Order().ToArray();

        callbackNames
            .Should()
            .Equal(
                Names("clientCallbacks"),
                "an IWebHubClient rename must be made in contracts/web-hub-contract.json too (DE-24)"
            );
    }

    private static string[] Names(string property) =>
        [.. Contract.GetProperty(property).EnumerateArray().Select(name => name.GetString()!).Order()];

    private static JsonElement LoadContract()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "web-hub-contract.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }
}
