using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace DiagnosticService.UnitTests.Hosting;

/// <summary>
///     <c>DiagServiceSettings:Urls</c> must decide where the service listens (G9).
///     <c>WebApplicationFactory</c> uses TestServer, which never binds a socket and ignores
///     <c>app.Urls</c>, so any in-process assertion passes with the override deleted. This runs the
///     published service as a child process with a DIFFERENT <c>ASPNETCORE_URLS</c>, and connects.
/// </summary>
public sealed class ProgramListenerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task ConfiguredUrls_WinOverTheHostUrls_AndOnlyTheConfiguredPortListens()
    {
        int configuredPort = FreePort();
        int hostPort = FreePort();
        string spaDirectory = Path.Combine(Path.GetTempPath(), "g9-spa-" + Guid.NewGuid().ToString("N"));
        string serviceDll = Path.Combine(AppContext.BaseDirectory, "DiagnosticExplorer.Service.dll");
        File.Exists(serviceDll).Should().BeTrue("the service is built into the test output");

        ProcessStartInfo start = new("dotnet", $"\"{serviceDll}\"")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{hostPort}";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DiagServiceSettings__Urls__0"] = $"http://127.0.0.1:{configuredPort}";
        start.Environment["DiagServiceSettings__UseSpaProxy"] = "true";
        start.Environment["DiagServiceSettings__SpaProxy"] = "http://localhost:4201";
        start.Environment["DiagServiceSettings__SpaDirectory"] = spaDirectory;
        // Keep the agent half of the service out of it: this test is only about the listener.
        start.Environment["DiagnosticExplorer__Enabled"] = "false";

        using Process service = Process.Start(start)!;
        // Drain the pipes so a chatty child cannot block on a full buffer.
        service.OutputDataReceived += (_, _) => { };
        service.ErrorDataReceived += (_, _) => { };
        service.BeginOutputReadLine();
        service.BeginErrorReadLine();
        try
        {
            using CancellationTokenSource ceiling = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            ceiling.CancelAfter(Bound);

            HttpResponseMessage? response = null;
            while (response == null)
            {
                ceiling.Token.ThrowIfCancellationRequested();
                service.HasExited.Should().BeFalse("the service must stay up while the test connects to it");
                try
                {
                    response = await Http.PostAsync(
                        $"http://127.0.0.1:{configuredPort}/web-hub/negotiate?negotiateVersion=1",
                        null,
                        ceiling.Token
                    );
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ceiling.Token);
                }
            }

            response.StatusCode.Should().Be(HttpStatusCode.OK, "the configured port serves the hub");
            using TcpClient hostPortProbe = new();
            Func<Task> connectHostPort = () =>
                hostPortProbe
                    .ConnectAsync(IPAddress.Loopback, hostPort, TestContext.Current.CancellationToken)
                    .AsTask();
            await connectHostPort.Should().ThrowAsync<SocketException>("the host's own URL was replaced, not added to");
        }
        finally
        {
            // Only the child this test started: its id came from Process.Start above.
            service.Kill(entireProcessTree: true);
            await service.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static int FreePort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
