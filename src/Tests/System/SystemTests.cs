using System.Diagnostics.CodeAnalysis;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using FluentAssertions;
using FluentAssertions.Web;
using Microsoft.Playwright;
using mu88.Shared.Testing.Assertions;
using mu88.Shared.Testing.Docker;
using mu88.Shared.Testing.Playwright;
using mu88.Shared.Testing.SystemTests;
using NUnit.Framework;

namespace Tests.System;

[Category("System")]
public class SystemTests : SystemTestsBase
{
    private const string AppNetworkAlias = "thisisyourlife";

    protected override string SubPath => "/thisIsYourLife";

    protected override TimeSpan Timeout => TimeSpan.FromMinutes(5);

    [Test]
    [SuppressMessage("IDisposableAnalyzers.Correctness",
        "IDISP014:Use a single instance of HttpClient",
        Justification = "Each test has a different mapped container port, so it owns one scoped HttpClient for that base address.")]
    public async Task AppRunningInDocker_ShouldBeHealthy()
    {
        // Arrange
        await using var network = new NetworkBuilder().Build();
        await network.CreateAsync(CancellationToken);
        await using var container = await StartAppInDockerAsync(network, CancellationToken);
        using var httpClient = new HttpClient { BaseAddress = GetAppBaseAddress(container) };

        // Act
        using var healthCheckResponse = await httpClient.GetAsync("healthz", CancellationToken);
        using var appResponse = await httpClient.GetAsync("/", CancellationToken);
        var appContent = await appResponse.Content.ReadAsStringAsync(CancellationToken);

        // Assert
        await container.LogsShouldNotContainWarningsAsync(CancellationToken);
        await healthCheckResponse.HealthCheckShouldBeHealthyAsync(CancellationToken);
        await container.HealthCheckToolShouldSucceedAsync($"http://127.0.0.1:8080{SubPath}/healthz", CancellationToken);
        appResponse.Should().Be200Ok();
        appContent.Should().Contain("<title>This is your life</title>");
    }

    [Test]
    public async Task AppRunningInDocker_ShouldRenderMapWithAnimatedSpinnerWithoutJavaScriptErrors()
    {
        // Arrange
        await using var network = new NetworkBuilder().Build();
        await network.CreateAsync(CancellationToken);
        await using var container = await StartAppInDockerAsync(network, CancellationToken);
        await using var playwrightSession = await PlaywrightSession.StartAsync(PlaywrightImages.GetServerImageTag("noble"), network, CancellationToken);
        var page = await playwrightSession.Browser.NewPageAsync();
        var javaScriptErrors = new List<string>();
        page.PageError += (_, error) => javaScriptErrors.Add(error);

        // Act
        await page.GotoAsync($"http://{AppNetworkAlias}:8080{SubPath}/", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.WaitForSelectorAsync("#mapid.leaflet-container");
        var spinnerIsRegistered = await page.EvaluateAsync<bool>("() => typeof window.Spinner === 'function' && typeof L.Map.prototype.spin === 'function'");
        var spinnerIsAnimatedAndRemoved = await page.EvaluateAsync<bool[]>(
            @"() => {
                const spinnerDiv = document.createElement('div');
                spinnerDiv.style.width = '100px';
                spinnerDiv.style.height = '100px';
                document.body.appendChild(spinnerDiv);
                const map = L.map(spinnerDiv).setView([0, 0], 1);
                try {
                    map.spin(true);
                    const lineAnimations = Array.from(spinnerDiv.querySelectorAll('.spinner *')).flatMap(line => line.getAnimations());
                    const isAnimated = lineAnimations.some(animation => animation.effect.getKeyframes().length > 0);
                    map.spin(false);
                    const isRemoved = spinnerDiv.querySelector('.spinner') === null;
                    return [isAnimated, isRemoved];
                } finally {
                    map.remove();
                    spinnerDiv.remove();
                }
            }");

        // Assert
        javaScriptErrors.Should().BeEmpty();
        spinnerIsRegistered.Should().BeTrue();
        spinnerIsAnimatedAndRemoved.Should().Equal(true, true);
    }

    private static async Task<IContainer> StartAppInDockerAsync(INetwork network, CancellationToken cancellationToken)
    {
        var containerImageTag = DockerImageBuilder.GenerateContainerImageTag();
        await BuildDockerImageOfAppAsync(containerImageTag, cancellationToken);

        var container = new ContainerBuilder($"webapp:{containerImageTag}-chiseled")
            .WithNetwork(network)
            .WithNetworkAliases(AppNetworkAlias)
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("Content root path: /app",
                    strategy => strategy.WithTimeout(TimeSpan.FromSeconds(30)))) // as it's a chiseled container, waiting for the port does not work
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    private static async Task BuildDockerImageOfAppAsync(string containerImageTag, CancellationToken cancellationToken)
    {
        var rootDirectory = Directory.GetParent(Environment.CurrentDirectory)?.Parent?.Parent?.Parent ?? throw new NullReferenceException();
        var projectFile = Path.Join(rootDirectory.FullName, "WebApp", "WebApp.csproj");
        await DockerImageBuilder.BuildAsync(projectFile, containerImageTag, "webapp", rootDirectory.FullName, cancellationToken);
    }
}
